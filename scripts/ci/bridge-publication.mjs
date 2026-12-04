import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {command, GitHub, policy, policyHash, readJson, requireThat, save, sha256} from './lib.mjs';

export const bridge = Object.freeze({source_ref:'refs/heads/chore/spec-014-rollback-bridge',
  source_sha:'d59ca84922c5f6249233a01b9bda1a047fc22761', control_ref:'refs/heads/main',
  classification:'bridge'});
const ciPath = '.github/workflows/ci.yml';
const publicationPath = '.github/workflows/bridge-publication.yml';
const validId = value => typeof value === 'string' && /^[1-9]\d{0,19}$/.test(value);
const validSha = value => typeof value === 'string' && /^[a-f0-9]{40}$/.test(value);
const validDigest = value => typeof value === 'string' && /^sha256:[a-f0-9]{64}$/.test(value);
const onRepo = run => run.repository?.full_name === policy.repository && run.head_repository?.full_name === policy.repository;

export function bridgeContext(kind, env = process.env) {
  const workflow = kind === 'ci' ? ciPath : publicationPath;
  requireThat(['ci','hardening'].includes(kind) && env.GITHUB_REPOSITORY === policy.repository &&
    env.GITHUB_REF === bridge.control_ref && env.GITHUB_EVENT_NAME === 'workflow_dispatch' &&
    env.GITHUB_WORKFLOW_REF === `${policy.repository}/${workflow}@${bridge.control_ref}` &&
    validSha(env.GITHUB_SHA) && env.GITHUB_WORKFLOW_SHA === env.GITHUB_SHA &&
    env.ENVER_BRIDGE_SOURCE_REF === bridge.source_ref && env.ENVER_BRIDGE_SOURCE_SHA === bridge.source_sha,
  'UNTRUSTED_BRIDGE_CONTEXT');
  return {...bridge, control_sha:env.GITHUB_WORKFLOW_SHA};
}

export function validateBridgePublisher(env = process.env) {
  const context = bridgeContext('hardening', env);
  requireThat(env.ENVER_PUBLISH_ENVIRONMENT === 'bridge-publication', 'BRIDGE_PUBLISH_ENVIRONMENT');
  return context;
}

export async function checkSourceRef(api = new GitHub()) {
  const ref = await api.request(`/repos/${policy.repository}/git/ref/${bridge.source_ref.slice(5)}`);
  requireThat(ref.ref === bridge.source_ref && ref.object?.type === 'commit' && ref.object.sha === bridge.source_sha, 'BRIDGE_REF_MOVED');
}

export function validateBridgeCiRun(run, id, attempt, context) {
  requireThat(validId(id) && validId(attempt) && String(run.id) === id && String(run.run_attempt) === attempt &&
    onRepo(run) && run.path === ciPath && run.event === 'workflow_dispatch' && run.head_branch === 'main' &&
    run.head_sha === context.control_sha && run.status === 'completed' && run.conclusion === 'success', 'BRIDGE_CI_RUN');
}

export function makeBridgeEvidence(ci, context, run, attempt, reportHash) {
  requireThat(validId(run) && validId(attempt) && ci.repository === policy.repository && ci.sha === bridge.source_sha &&
    ci.run === run && ci.attempt === attempt && ci.policyHash === policyHash && ci.approved === true, 'BRIDGE_CI_REPORT');
  const builds = ci.results?.filter(x => x.control === 'docker_build');
  const build = builds?.[0]?.details;
  requireThat(builds?.length === 1 && builds[0].state === 'PASS' && build?.sha === bridge.source_sha &&
    build.run === run && build.attempt === attempt && validDigest(build.manifestDigest) &&
    /^[a-f0-9]{64}$/.test(build.artifactHash ?? '') && /^[a-f0-9]{64}$/.test(reportHash), 'BRIDGE_OCI_EVIDENCE');
  return {...context, ci_run_id:run, ci_attempt:attempt, candidate_digest:build.manifestDigest,
    artifact_hash:build.artifactHash, ci_report_hash:reportHash};
}

export function validateBridgeEvidence(actual, expected) {
  requireThat(actual && Object.keys(actual).length === Object.keys(expected).length &&
    Object.entries(expected).every(([key,value]) => actual[key] === value), 'BRIDGE_EVIDENCE_MISMATCH');
}

export function validateBridgeApproval(approval, binding, hardeningRun, hardeningAttempt, hardeningHash) {
  requireThat(validId(hardeningRun) && validId(hardeningAttempt) && /^[a-f0-9]{64}$/.test(hardeningHash) &&
    approval.classification === 'bridge' && approval.branch === bridge.source_ref.slice(11) &&
    approval.repository === policy.repository && approval.sha === bridge.source_sha && approval.workflowSha === binding.control_sha &&
    approval.source_ref === bridge.source_ref && approval.source_sha === bridge.source_sha && approval.control_ref === bridge.control_ref &&
    approval.control_sha === binding.control_sha && approval.ci_run_id === binding.ci_run_id && approval.ci_attempt === binding.ci_attempt &&
    approval.ciRun === binding.ci_run_id && approval.ciAttempt === binding.ci_attempt &&
    approval.hardening_run_id === hardeningRun && approval.hardening_attempt === hardeningAttempt &&
    approval.hardeningRun === hardeningRun && approval.hardeningAttempt === hardeningAttempt &&
    approval.manifestDigest === binding.candidate_digest && approval.candidate_digest === binding.candidate_digest &&
    approval.artifactHash === binding.artifact_hash && approval.evidenceHashes?.ci === binding.ci_report_hash &&
    approval.evidenceHashes?.hardening === hardeningHash && approval.policyHash === policyHash &&
    approval.tag === `candidate-${bridge.source_sha}-${binding.ci_run_id}-${binding.ci_attempt}`,
  'BRIDGE_APPROVAL_SCOPE');
}

export async function readBridgeEvidence(api, run, attempt, dir) {
  const artifact = await api.artifact(run, `bridge-ci-${run}-${attempt}`);
  fs.mkdirSync(dir, {recursive:true, mode:0o700});
  const file = path.join(dir, 'bridge-ci.zip');
  fs.writeFileSync(file, await api.download(artifact), {flag:'wx', mode:0o600});
  try {
    requireThat(command('unzip',['-Z1',file]).stdout.trim() === 'bridge-ci.json', 'BRIDGE_ARTIFACT_CONTENTS');
    return JSON.parse(command('unzip',['-p',file,'bridge-ci.json']).stdout);
  } finally { fs.rmSync(file, {force:true}); }
}

if (process.argv[1] && fileURLToPath(import.meta.url) === path.resolve(process.argv[1])) {
  try {
    const context = bridgeContext('ci');
    requireThat(command('git',['rev-parse','HEAD']).stdout.trim() === context.control_sha, 'BRIDGE_CONTROL_CHECKOUT');
    if (process.argv[2] === 'preflight') await checkSourceRef();
    else {
      requireThat(process.argv[2] === 'seal' && process.argv.length === 5, 'BRIDGE_ACTION');
      const report = process.argv[3];
      save(process.argv[4], makeBridgeEvidence(readJson(report), context, process.env.GITHUB_RUN_ID,
        process.env.GITHUB_RUN_ATTEMPT, sha256(fs.readFileSync(report))));
    }
  } catch (error) { console.error(error.code || 'BRIDGE_CONTROL_FAILED'); process.exitCode = 1; }
}
