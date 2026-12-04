import {GitHub, policy, policyHash, requireThat} from '../ci/lib.mjs';
import {jsonFromArtifact} from './candidates.mjs';

const source = 'd59ca84922c5f6249233a01b9bda1a047fc22761';
const digest = 'sha256:bc0d22df9c42146d1951f61184ace654df24fb8417a75c735e195e9c72172020';
const artifactHash = '3a9a0bca942a8ae6168a1ada47828166ec6520f75ad8bfde1889108cc296fd47';
const ciHash = '18edd36fa74006f9b2db671390b6816726f6f313c322b584d5330bd685210817';
const hardeningHash = 'e3c6926f998a0fc07a9db8ce65d3e0cc191e038d685da71b0dcea17fd2b357dd';
export const bridgeApprovalPin = Object.freeze({
  schema:1, repository:policy.repository, classification:'bridge', branch:'chore/spec-014-rollback-bridge',
  source_ref:'refs/heads/chore/spec-014-rollback-bridge', source_sha:source, sha:source,
  manifestDigest:digest, candidate_digest:digest, artifactHash,
  tag:`candidate-${source}-47281591756-1`, ecr:`${policy.aws.registry}/${policy.aws.repository}`,
  ci_run_id:'47281591756', ciRun:'47281591756', ci_attempt:'1', ciAttempt:'1',
  hardening_run_id:'47283982687', hardeningRun:'47283982687', hardening_attempt:'1', hardeningAttempt:'1',
  control_ref:'refs/heads/main', control_sha:'b24fe707e69cba37ea280d1c444d73c2d2fb0311',
  workflowSha:'b24fe707e69cba37ea280d1c444d73c2d2fb0311',
  createdAt:'2026-12-04T06:51:41.753Z', expiresAt:'2026-12-11T06:51:41.753Z', policy:policy.version, policyHash,
});
const approvalArtifact = Object.freeze({name:'approved-candidate-47283982687-1', id:15816711612,
  digest:'sha256:7daf9a0f036ec5a7b82ef1c1eaf15759015b9dd083e6278a28461192a1f6d1f1'});
const previous = 'sha256:779b5c3f3025732c9e88e1f6180197027b6e9141fef94959e02deefa8a1e20af';
const pinnedFields = (record, expected) => !!record && Object.entries(expected).every(([key, value]) => record[key] === value);

export function validateBridgeApproval(a, now = Date.now()) {
  requireThat(pinnedFields(a, bridgeApprovalPin) && pinnedFields(a.evidenceHashes, {ci:ciHash, hardening:hardeningHash}), 'BRIDGE_APPROVAL_PIN');
  const controls = a.securityResults;
  requireThat(Array.isArray(controls) && controls.every(r => r && ['PASS','NOT EXECUTED'].includes(r.state)) &&
    new Set(controls.map(r => r.control)).size === controls.length &&
    ['verify_candidate', ...policy.requiredHardening].every(c => controls.some(r => r.control === c && r.state === 'PASS')), 'BRIDGE_APPROVAL_CONTROLS');
  requireThat(Number.isFinite(now) && now >= Date.parse(a.createdAt) && now < Date.parse(a.expiresAt), 'BRIDGE_APPROVAL_WINDOW', 'BLOCKED');
  return a;
}

// Admission verifies publication provenance only. The independently qualified
// rollout must enforce a fresh CLEAN inventory, exact live 779b5c baseline,
// and an A receipt before B. Final rollback requires both hosts on the bridge.
export async function admitBridgeInstallation({mode,target}, api = new GitHub(), now, readJson = jsonFromArtifact) {
  requireThat(mode === 'bridge-installation' && (target === 'A' || target === 'B'), 'BRIDGE_USAGE');
  const p = bridgeApprovalPin;
  const base = `/repos/${policy.repository}`;
  const approval = await api.artifact(p.hardeningRun, approvalArtifact.name);
  requireThat(pinnedFields(approval, approvalArtifact) && approval.expired === false, 'BRIDGE_APPROVAL_ARTIFACT');
  const a = validateBridgeApproval((await readJson(api, approval, 'approved.json')).value, now);
  for (const [id, file] of [[p.ciRun,'ci.yml'], [p.hardeningRun,'bridge-publication.yml']]) {
    const run = await api.request(`${base}/actions/runs/${id}`);
    requireThat(String(run.id) === id && run.repository?.full_name === policy.repository &&
      run.head_repository?.full_name === policy.repository && run.path === `.github/workflows/${file}` &&
      run.head_branch === 'main' && run.head_sha === p.control_sha && run.event === 'workflow_dispatch' &&
      run.status === 'completed' && run.conclusion === 'success' && String(run.run_attempt) === '1', 'BRIDGE_RUN_PIN');
  }
  const jobs = await api.pages(`${base}/actions/runs/${p.hardeningRun}/attempts/${p.hardeningAttempt}/jobs`, 'jobs');
  for (const name of ['Hardening Gate','Publish Approved Candidate']) {
    const matches = jobs.filter(job => job.name === `harden_and_publish / ${name}`);
    requireThat(matches.length === 1 && matches[0].status === 'completed' && matches[0].conclusion === 'success', 'BRIDGE_PUBLICATION_JOBS');
  }
  const read = async (run, name, file) => readJson(api, await api.artifact(run,name),file);
  const ci = await read(p.ciRun, `ci-report-${p.ciRun}-1`, 'ci-report.json');
  const hard = await read(p.hardeningRun, `hardening-report-${p.hardeningRun}-1`, 'hardening-report.json');
  const sealed = await read(p.ciRun, `bridge-ci-${p.ciRun}-1`, 'bridge-ci.json');
  requireThat(ci.hash === ciHash && hard.hash === hardeningHash && pinnedFields(ci.value, {repository:p.repository,
    sha:source, run:p.ciRun, attempt:p.ciAttempt, approved:true, policyHash}) &&
    pinnedFields(hard.value, {repository:p.repository, sha:source, workflowSha:p.control_sha,
      run:p.hardeningRun, attempt:p.hardeningAttempt, ciReportHash:ciHash, ciApproved:true, policyHash}) &&
    pinnedFields(hard.value.candidate, {sha:source, run:p.ciRun, attempt:p.ciAttempt, manifestDigest:digest, artifactHash}) &&
    pinnedFields(sealed.value, {classification:'bridge', source_ref:p.source_ref, source_sha:source, control_ref:p.control_ref,
      control_sha:p.control_sha, ci_run_id:p.ciRun, ci_attempt:p.ciAttempt, candidate_digest:digest,
      artifact_hash:artifactHash, ci_report_hash:ciHash}), 'BRIDGE_REPORT_BINDING');
  // Recheck after the GitHub reads so a slow preflight cannot admit an expired approval.
  validateBridgeApproval(a, now);
  return Object.freeze({approval:a, target, instance:policy.aws.instances[target], expectedPrevious:previous,
    disposition:'ADMITTED_FOR_STAGING_ONLY', executionAuthorized:false});
}
