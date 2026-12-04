import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {Closed, requireThat, command, root, policy, evidence, readJson, save, sha256, identity, digest, filesBelow, output, GitHub} from '../ci/lib.mjs';
import {resolve, verifyApproval} from './candidates.mjs';
import {admitBridgeInstallation} from './bridge-admission.mjs';
import {release, targetPlan, assertTarget, requireWindow, validAPass, approvalId} from './single-target-gate.mjs';
import {sameRun} from './same-run.mjs';
import {evidencePin, makeEvidence, verifyDocument} from './host-evidence.mjs';
import {SessionBudget, BudgetExceeded, seconds as time} from './session-budget.mjs';
import os from 'node:os';

export function validateDispatch(env = process.env) {
  requireThat(env.GITHUB_REPOSITORY === policy.repository && env.GITHUB_EVENT_NAME === 'workflow_dispatch' && env.GITHUB_REF === 'refs/heads/develop', 'UNTRUSTED_DISPATCH');
  requireThat(!env.GITHUB_ACTOR?.endsWith('[bot]') && env.GITHUB_ACTOR, 'HUMAN_DISPATCH_REQUIRED');
  const triggering = env.GITHUB_TRIGGERING_ACTOR || env.GITHUB_ACTOR;
  requireThat(!triggering.endsWith('[bot]') && env.GITHUB_RUN_ATTEMPT === '1', 'DEPLOY_RERUN_OR_BOT_REQUIRES_RECONCILIATION', 'BLOCKED');
  const actors = (env.ENVER_DEPLOY_ACTORS || '').split(',').map(s => s.trim()).filter(Boolean);
  requireThat(actors.length > 0 && actors.includes(env.GITHUB_ACTOR) && actors.includes(triggering), 'AUTHORIZED_DEPLOY_ACTORS_REQUIRED', 'BLOCKED');
  requireThat(env.ENVER_ENVIRONMENT === policy.environment, 'DEPLOY_ENVIRONMENT');
}
function configured() {
  validateDispatch();
  requireThat(process.env.ENVER_DEPLOY_ENABLED === 'true', 'DEPLOY_CONFIGURATION_PENDING', 'BLOCKED');
  requireThat(process.env.ENVER_DEPLOY_ROLE === `arn:aws:iam::${policy.aws.account}:role/enver-github-deploy-dev`, 'DEPLOY_ROLE_CONFIGURATION_PENDING', 'BLOCKED');
}
export class AWSPlane {
  constructor(s, persist = () => {}, preflight, run = command) {
    this.s = s; this.persist = persist; this.preflight = preflight; this.run = run;
  }
  aws(service, operation, args = [], stage = this.preflight) {
    return JSON.parse(this.run('aws', [service, operation, '--region', policy.aws.region, '--output', 'json', ...args], {
      timeout: stage.timeout(), killSignal: 'SIGKILL',
      env: {...process.env, AWS_MAX_ATTEMPTS:'1', AWS_RETRY_MODE:'standard', AWS_PAGER:'', AWS_CLI_AUTO_PROMPT:'off',
        AWS_EC2_METADATA_DISABLED:'true', AWS_CONFIG_FILE:'/dev/null', AWS_SHARED_CREDENTIALS_FILE:'/dev/null'},
    }).stdout || '{}');
  }
  async document() {
    // Custodian-verified sole/default/latest v1 inventory; no runtime ListDocumentVersions grant.
    const custodian = Object.freeze({account: '926925605666', region: 'us-east-1', name: 'ENVER-Dev-ImageDeployment-v1', version: '1', hash: 'dc29cfde4eee4a2de05c6a36e10f057ed5821f91ed469c54a6afcef568f8ab6f'});
    const sourceBytes = fs.readFileSync(path.join(root, 'scripts/deploy/ssm-document.json'));
    requireThat(policy.aws.account === custodian.account && policy.aws.region === custodian.region
      && policy.aws.ssmDocument === custodian.name && policy.aws.ssmVersion === custodian.version
      && sha256(sourceBytes) === custodian.hash, 'SSM_CUSTODIAN_PIN_MISMATCH', 'BLOCKED');
    const expected = JSON.parse(sourceBytes.toString('utf8'));
    const pinned = ['--name', custodian.name, '--document-version', custodian.version];
    const live = this.aws('ssm', 'get-document', [...pinned, '--document-format', 'JSON']);
    const metadata = this.aws('ssm', 'describe-document', pinned)?.Document;
    // Content and hash metadata must describe the same explicitly pinned document/version.
    requireThat(live?.Name === policy.aws.ssmDocument && metadata?.Name === policy.aws.ssmDocument
      && live.DocumentVersion === policy.aws.ssmVersion && metadata.DocumentVersion === policy.aws.ssmVersion
      && live.Status === 'Active' && metadata.Status === 'Active'
      && live.DocumentType === 'Command' && metadata.DocumentType === 'Command'
      && live.DocumentFormat === 'JSON' && typeof live.Content === 'string'
      && metadata.Owner === policy.aws.account && metadata.SchemaVersion === expected.schemaVersion
      && metadata.DefaultVersion === custodian.version && metadata.LatestVersion === custodian.version
      && metadata.HashType === 'Sha256' && metadata.Hash === custodian.hash, 'SSM_DOCUMENT_NOT_PINNED', 'BLOCKED');
    const canonical = v => JSON.stringify(v, (key, value) => value && typeof value === 'object' && !Array.isArray(value) ? Object.fromEntries(Object.entries(value).sort(([a], [b]) => a.localeCompare(b))) : value);
    requireThat(canonical(JSON.parse(live.Content)) === canonical(expected), 'SSM_DOCUMENT_NOT_PINNED', 'BLOCKED');
    requireThat(sha256(live.Content) === metadata.Hash, 'SSM_DOCUMENT_RAW_HASH_MISMATCH', 'BLOCKED');
    requireThat(!this.s.documentHash || this.s.documentHash === metadata.Hash, 'SSM_DOCUMENT_CHANGED', 'BLOCKED');
    this.s.documentHash = metadata.Hash;
  }
  async ecr(manifestDigest) {
    digest(manifestDigest);
    const r = this.aws('ecr', 'describe-images', ['--repository-name', policy.aws.repository, '--image-ids', 'imageDigest=' + manifestDigest]);
    requireThat(r.imageDetails?.length === 1 && r.imageDetails[0].imageDigest === manifestDigest, 'ECR_CANDIDATE_ABSENT');
  }
  async reconcile(node, commandId, stage) {
    const instance = assertTarget(this.s, node, policy.aws.instances);
    requireThat(/^[0-9a-f-]{36}$/.test(commandId || ''), 'SSM_COMMAND_ID_UNCERTAIN', 'BLOCKED');
    const saved=this.s.nodes[node];
    while (stage.open()) {
      let r;
      try { r = this.aws('ssm', 'get-command-invocation', ['--command-id', commandId, '--instance-id', instance],stage); }
      catch (error) { if (error instanceof BudgetExceeded) break; await stage.pause(5000); continue; }
      requireThat(r.CommandId === commandId && r.InstanceId === instance && r.DocumentName === policy.aws.ssmDocument &&
        r.DocumentVersion === policy.aws.ssmVersion && r.PluginName === 'EnverFixedImageOperation', 'INVOCATION_SCOPE');
      if (['Pending', 'InProgress', 'Delayed', 'Cancelling'].includes(r.Status)) {
        saved.fixedCommand.state=r.Status; await stage.pause(5000); continue;
      }
      requireThat(['Success', 'Failed', 'Cancelled', 'TimedOut'].includes(r.Status), 'SSM_UNKNOWN_TERMINAL', 'BLOCKED');
      saved.fixedCommand.state=r.Status;saved.uncertain=false;this.persist(this.s);
      return r;
    }
    throw new BudgetExceeded(stage.name);
  }
  async remote(node, operation, manifestDigest, stage) {
    const instance = assertTarget(this.s, node, policy.aws.instances);
    requireThat(['snapshot', 'deploy', 'restore', 'verify', 'finalize'].includes(operation), 'REMOTE_OPERATION');
    requireThat(manifestDigest === (['snapshot','restore'].includes(operation) ? release.previous : release.candidate) || operation === 'verify' && manifestDigest === release.previous, 'IMAGE_SCOPE');
    requireThat(this.s.deploymentId === `${this.s.run}-${this.s.attempt}` && this.s.attempt === '1' && this.s.previousDigest === release.previous, 'DEPLOYMENT_BINDING');
    const params = {Operation: [operation], DesiredDigest: [digest(manifestDigest)], PreviousDigest: [digest(this.s.previousDigest || manifestDigest)], DeploymentId: [this.s.deploymentId]};
    const mutates = ['deploy', 'restore', 'finalize'].includes(operation);
    const saved=this.s.nodes[node];
    requireThat(!saved.uncertain,'SSM_COMMAND_MUST_SETTLE');
    stage.timeout();
    // Verify takes the same lock as restore, including when the send outcome is unknown.
    if (mutates) delete saved.mutationCommandId;
    delete saved.commandId;
    saved.fixedCommand={operation,digest:manifestDigest,id:null,state:'SUBMISSION_UNCONFIRMED'};
    (saved.fixedReceipts??=[]).push(saved.fixedCommand);
    saved.uncertain=true;this.persist(this.s);
    // Never resend send-command after timeout. Missing CommandId remains BLOCKED until operator reconciliation.
    const r = this.aws('ssm', 'send-command', ['--document-name', policy.aws.ssmDocument, '--document-version', policy.aws.ssmVersion,
      '--document-hash', this.s.documentHash, '--document-hash-type', 'Sha256', '--instance-ids', instance,
      '--parameters', JSON.stringify(params), '--timeout-seconds', '60', '--comment', `ENVER-${this.s.run}-${this.s.attempt}-${node}-${operation}`],stage);
    const id=r.Command?.CommandId;
    if (/^[a-f0-9-]{36}$/.test(id||'')) saved.fixedCommand.id=id;
    saved.fixedCommand.state='DISPATCH_SCOPE_UNVERIFIED';this.persist(this.s);
    requireThat(r.Command?.DocumentName === policy.aws.ssmDocument && r.Command?.InstanceIds?.length === 1 && r.Command.InstanceIds[0] === instance && saved.fixedCommand.id, 'DISPATCH_SCOPE', 'BLOCKED');
    saved.commandId=id;
    if (mutates) saved.mutationCommandId=id;
    saved.fixedCommand.state='DISPATCHED';this.persist(this.s);
    const first=stage.slot(`${stage.name}_FIRST_RECEIPT`,operation==='snapshot'?60:operation==='verify'?90:520);
    let result;
    try { result=await this.reconcile(node,id,first); }
    catch (error) {
      if (!(error instanceof BudgetExceeded)) throw error;
      saved.fixedCommand.reconcileStarted=true;this.persist(this.s);
      // A timeout changes the polling phase, not the command ID or the transaction.
      result=await this.reconcile(node,id,stage);
    }
    stage.check();
    requireThat(result.Status === 'Success' && result.ResponseCode === 0, 'REMOTE_OPERATION_FAILED');
    requireThat(!result.StandardErrorContent?.trim(), 'REMOTE_UNEXPECTED_STDERR');
    const receipt = JSON.parse(result.StandardOutputContent.trim());
    requireThat(receipt.schema === 1 && receipt.instance === instance && receipt.operation === operation && receipt.status === 'PASS', 'REMOTE_RECEIPT');
    return receipt;
  }
  async targets(nodes,stage) {
    requireThat(nodes?.length === 1, 'TARGET_HEALTH_SCOPE');
    const instance = assertTarget(this.s, nodes[0], policy.aws.instances);
    while (stage.open()) {
      let r;
      try { r=this.aws('elbv2', 'describe-target-health', ['--target-group-arn', policy.aws.targetGroup, '--targets', 'Id=' + instance + ',Port=8080'],stage); }
      catch (error) { if (error instanceof BudgetExceeded) break; await stage.pause(5000); continue; }
      stage.check();
      if (r.TargetHealthDescriptions?.length === 1 && r.TargetHealthDescriptions[0].Target.Id === instance && r.TargetHealthDescriptions[0].Target.Port === 8080 && r.TargetHealthDescriptions[0].TargetHealth.State === 'healthy') return 'PASS';
      await stage.pause(5000);
    }
    throw new BudgetExceeded(stage.name);
  }
}
async function priorAPass(s) {
  const run = process.env.ENVER_HOST_A_PASS_RUN || '';
  const inputHash = process.env.ENVER_HOST_A_PASS_ARTIFACT_SHA256 || '';
  if (s.target === 'A') { requireThat(!run && !inputHash, 'UNEXPECTED_A_RECEIPT_INPUT'); return; }
  requireThat(/^\d{1,20}$/.test(run) && run !== s.run && /^sha256:[a-f0-9]{64}$/.test(inputHash), 'A_PASS_RECEIPT_REQUIRED', 'BLOCKED');
  const api = new GitHub();
  const prior = await api.request('/repos/' + policy.repository + '/actions/runs/' + run);
  requireThat(String(prior.id) === run && prior.repository?.full_name === policy.repository && prior.head_repository?.full_name === policy.repository &&
    prior.path === '.github/workflows/deploy-dev.yml' && prior.head_branch === 'develop' && prior.head_sha === s.sha &&
    prior.event === 'workflow_dispatch' && prior.status === 'completed' && prior.conclusion === 'success' && prior.run_attempt === 1, 'A_PASS_RUN_NOT_TRUSTED', 'BLOCKED');
  const artifact = await api.artifact(run, 'deploy-state-summary-' + run + '-1');
  requireThat(artifact.digest === inputHash, 'A_PASS_ARTIFACT_PIN', 'BLOCKED');
  const bytes = await api.download(artifact, 256 * 1024);
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'enver-host-a-sealed-'));
  const file = path.join(dir, 'artifact.zip');
  try {
    fs.writeFileSync(file, bytes, {mode:0o600, flag:'wx'});
    requireThat(command('unzip', ['-Z1', file]).stdout.trim() === 'state.json', 'A_PASS_ARTIFACT_CONTENTS');
    const state = JSON.parse(command('unzip', ['-p', file, 'state.json'], {maxBuffer:512 * 1024}).stdout);
    requireThat(state.phase === 'summary' && state.deploymentOutcome === 'SUCCEEDED' && state.hostPass?.finalized === true &&
      state.hostPass.deploymentId === `${run}-1` && state.hostPass.uploads === 0 &&
      state.hostPass.evidenceDocumentName === evidencePin.name && state.hostPass.evidenceDocumentVersion === evidencePin.version &&
      state.hostPass.evidenceDocumentHash === evidencePin.hash &&
      validAPass(state.hostPass, {target:'B', run, current:s.run, repository:policy.repository, workflowSha:s.sha, documentHash:s.documentHash, receiptHash:state.hostPassSha256}, Date.now()), 'A_PASS_REQUIRED_CHECKS_MISSING', 'BLOCKED');
    s.hostAPass = {run, artifactDigest:artifact.digest};
  } finally { if (fs.existsSync(file)) fs.unlinkSync(file); fs.rmdirSync(dir); }
}
async function execute(phase) {
  if (phase === 'bridge_admission') {
    validateDispatch();
    const target = targetPlan(process.env.ENVER_TARGET_HOST, policy.aws.instances);
    const admission = await admitBridgeInstallation({mode:'bridge-installation', target:target.node});
    console.log(`${admission.disposition}: ${admission.target} ${admission.approval.manifestDigest}; executionAuthorized=false`);
    return;
  }
  configured();
  const plan = targetPlan(process.env.ENVER_TARGET_HOST, policy.aws.instances);
  requireThat(plan.node === 'B' ? /^\d{1,20}$/.test(process.env.ENVER_HOST_A_PASS_RUN || '') && /^sha256:[a-f0-9]{64}$/.test(process.env.ENVER_HOST_A_PASS_ARTIFACT_SHA256 || '') : !process.env.ENVER_HOST_A_PASS_RUN && !process.env.ENVER_HOST_A_PASS_ARTIFACT_SHA256, 'A_PASS_INPUT_SCOPE', 'BLOCKED');
  if (phase === 'validate') return;
  requireThat(phase === 'same_run', 'UNKNOWN_DEPLOY_PHASE');
  // B stays hard-disabled pending its separately authorized rollout and trusted A receipt readback.
  requireThat(plan.node === 'A', 'B_ROLLOUT_SEPARATE_AUTHORIZATION_REQUIRED', 'BLOCKED');
  const budget=new SessionBudget(Number(process.env.ENVER_OIDC_NOT_BEFORE_MS));
  const preflight=budget.preflight();preflight.check();
  requireThat(['AWS_ACCESS_KEY_ID','AWS_SECRET_ACCESS_KEY','AWS_SESSION_TOKEN'].every(k=>!!process.env[k]),'OIDC_SESSION_ENV_REQUIRED','BLOCKED');
  class PreflightGitHub extends GitHub {
    async request(...args) {
      // The existing GitHub request ceiling is 30 seconds. No request starts without room for it.
      if (preflight.remaining()<=31_000) throw new BudgetExceeded('GITHUB_PREFLIGHT');
      const response=await super.request(...args);preflight.check();return response;
    }
  }
  const api=new PreflightGitHub();
  const {rollbackInventory} = await resolve(api);
  const candidate = rollbackInventory.find(x => x.sha === release.source && x.manifestDigest === release.candidate && approvalId(x) === release.approval);
  const rollbackApproval = rollbackInventory.find(x => x.manifestDigest === release.previous);
  requireWindow(candidate, rollbackApproval, Date.now());
  const id = identity();
  requireThat(id.sha === process.env.GITHUB_SHA, 'WORKFLOW_REVISION_SCOPE');
  const s = {...id, phase:'summary', deploymentId:`${id.run}-${id.attempt}`, candidate, rollbackApproval, previousDigest:release.previous,
    instance:plan.instance, target:plan.node, nodes:{[plan.node]:{}}, deploymentOutcome:'NOT_STARTED'};
  const persist = state => save(path.join(evidence,'current','state.json'), state);
  const plane = new AWSPlane(s, persist, preflight);
  const who = plane.aws('sts','get-caller-identity');
  requireThat(who.Account === policy.aws.account && who.Arn.startsWith(`arn:aws:sts::${policy.aws.account}:assumed-role/enver-github-deploy-dev/`), 'DEPLOY_IDENTITY');
  await verifyApproval(candidate,api); await verifyApproval(rollbackApproval,api);
  await plane.ecr(release.candidate); await plane.ecr(release.previous); await plane.document();
  // No snapshot/deploy before live fixed document owner/version/bytes/grant and independent old-image baseline.
  verifyDocument(plane.aws.bind(plane)); s.evidenceDocumentHash=evidencePin.hash;
  await priorAPass(s);
  await plane.targets([plan.node],preflight.slot('PREFLIGHT_ALB',time.baselineAlb));
  const result = await sameRun(s, {
    now:Date.now, persist, budget,
    fixed: ({node,op,digest,stage}) => plane.remote(node,op,digest,stage),
    target: ({node,stage}) => plane.targets([node],stage),
    ...makeEvidence(plane,s),
  },policy.aws.instances);
  requireThat(result === 'SUCCEEDED', result, result === 'BLOCKED_RECOVERED' ? 'BLOCKED' : 'CRITICAL');
}
if (process.argv[1] && fileURLToPath(import.meta.url) === path.resolve(process.argv[1])) {
  try { await execute(process.argv[2]); console.log(`${process.argv[2]}: VERIFIED`); }
  catch (e) {
    console.log(e instanceof Closed ? `${e.state}: ${e.code}` : e instanceof BudgetExceeded ? `BLOCKED: ${e.message}` : 'BLOCKED: DEPLOYMENT_OPERATION_ERROR'); process.exitCode = 1;
  }
}
