import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import {bridge, bridgeContext, checkSourceRef, validateBridgeCiRun, makeBridgeEvidence,
  validateBridgeEvidence, validateBridgeApproval, validateBridgePublisher} from '../ci/bridge-publication.mjs';
import {policy, policyHash, validateRun} from '../ci/lib.mjs';

const repo = {full_name:policy.repository};
const controlSha = 'a'.repeat(40);
const hash = 'b'.repeat(64);
const manifestDigest = `sha256:${'c'.repeat(64)}`;
const context = {...bridge, control_sha:controlSha};
const validEnv = workflow => ({GITHUB_REPOSITORY:policy.repository, GITHUB_REF:bridge.control_ref,
  GITHUB_EVENT_NAME:'workflow_dispatch', GITHUB_WORKFLOW_REF:`${policy.repository}/.github/workflows/${workflow}.yml@${bridge.control_ref}`,
  GITHUB_SHA:controlSha, GITHUB_WORKFLOW_SHA:controlSha,
  ENVER_BRIDGE_SOURCE_REF:bridge.source_ref, ENVER_BRIDGE_SOURCE_SHA:bridge.source_sha});
const run = {id:123, run_attempt:2, repository:repo, head_repository:repo, path:'.github/workflows/ci.yml',
  event:'workflow_dispatch', head_branch:'main', head_sha:controlSha, status:'completed', conclusion:'success'};
const ci = {repository:policy.repository, sha:bridge.source_sha, policyHash, run:'123', attempt:'2', approved:true,
  results:[{control:'docker_build', state:'PASS', details:{sha:bridge.source_sha, run:'123', attempt:'2', manifestDigest, artifactHash:hash}}]};

test('exact source and main caller only; no branch, tag, fork, wildcard or SHA substitutes', async () => {
  assert.deepEqual(bridgeContext('ci', validEnv('ci')), context);
  assert.deepEqual(bridgeContext('hardening', validEnv('bridge-publication')), context);
  for (const change of [{GITHUB_REF:'refs/heads/develop'}, {GITHUB_REPOSITORY:'fork/ENVER-Backend'},
    {GITHUB_EVENT_NAME:'pull_request'}, {GITHUB_WORKFLOW_SHA:bridge.source_sha},
    {GITHUB_WORKFLOW_REF:validEnv('hardening').GITHUB_WORKFLOW_REF}, {ENVER_BRIDGE_SOURCE_SHA:controlSha},
    ...['refs/heads/release','refs/tags/chore/spec-014-rollback-bridge','refs/heads/chore/*'].map(ref => ({ENVER_BRIDGE_SOURCE_REF:ref}))]) {
    assert.throws(() => bridgeContext('hardening', {...validEnv('bridge-publication'), ...change}), /UNTRUSTED_BRIDGE_CONTEXT/);
  }
  const fake = sha => ({request:async url => {
    assert.equal(url, `/repos/${policy.repository}/git/ref/heads/chore/spec-014-rollback-bridge`);
    return {ref:bridge.source_ref, object:{type:'commit', sha}};
  }});
  await checkSourceRef(fake(bridge.source_sha));
  await assert.rejects(checkSourceRef(fake(controlSha)), /BRIDGE_REF_MOVED/);
});

test('CI identity pins repo, exact run and attempt, dispatch on main and control SHA', () => {
  validateBridgeCiRun(run,'123','2',context);
  for (const bad of [{id:124}, {run_attempt:3}, {head_branch:'develop'}, {event:'pull_request'}, {head_sha:bridge.source_sha},
    {head_repository:{full_name:'fork/ENVER-Backend'}}, {path:'.github/workflows/hardening.yml'}, {conclusion:'failure'}]) {
    assert.throws(() => validateBridgeCiRun({...run,...bad},'123','2',context), /BRIDGE_CI_RUN/);
  }
  assert.throws(() => validateRun(run, bridge.source_sha, 'ci'), /UNTRUSTED_RUN/);
  const develop = {...run, head_branch:'develop', head_sha:controlSha, event:'push'};
  validateRun(develop, controlSha, 'ci');
  assert.throws(() => validateBridgeCiRun(develop,'123','2',context), /BRIDGE_CI_RUN/);
});

test('publisher refuses development or a missing environment in the bridge context', () => {
  const env = validEnv('bridge-publication');
  assert.deepEqual(validateBridgePublisher({...env, ENVER_PUBLISH_ENVIRONMENT:'bridge-publication'}), context);
  for (const value of [undefined, 'development', 'main', '*']) {
    assert.throws(() => validateBridgePublisher({...env, ENVER_PUBLISH_ENVIRONMENT:value}), /BRIDGE_PUBLISH_ENVIRONMENT/);
  }
});

test('CI evidence and approval cannot substitute a source, run, digest, artifact or develop candidate', () => {
  const binding = makeBridgeEvidence(ci,context,'123','2',hash);
  validateBridgeEvidence(binding,binding);
  for (const key of Object.keys(binding)) assert.throws(() => validateBridgeEvidence({...binding,[key]:'wrong'},binding), /BRIDGE_EVIDENCE_MISMATCH/);
  assert.throws(() => makeBridgeEvidence({...ci,sha:controlSha},context,'123','2',hash), /BRIDGE_CI_REPORT/);
  const approval = {...binding, branch:bridge.source_ref.slice(11), repository:policy.repository, sha:bridge.source_sha,
    workflowSha:controlSha, manifestDigest, artifactHash:hash, ciRun:'123', ciAttempt:'2', hardeningRun:'456', hardeningAttempt:'1',
    hardening_run_id:'456', hardening_attempt:'1', evidenceHashes:{ci:hash, hardening:hash}, policyHash,
    tag:`candidate-${bridge.source_sha}-123-2`};
  validateBridgeApproval(approval,binding,'456','1',hash);
  for (const bad of [{branch:'develop'}, {classification:'normal'}, {workflowSha:bridge.source_sha}, {hardening_attempt:'2'},
    {ci_run_id:'789'}, {ciAttempt:'3'}, {candidate_digest:`sha256:${hash}`}, {tag:'candidate-95ee6f1'}, {evidenceHashes:{ci:controlSha}}]) {
    assert.throws(() => validateBridgeApproval({...approval,...bad},binding,'456','1',hash), /BRIDGE_APPROVAL_SCOPE/);
  }
});

test('workflow checks every source checkout and separates the privileged caller', () => {
  const read = file => fs.readFileSync(new URL(`../../.github/workflows/${file}.yml`, import.meta.url),'utf8').replaceAll('\r\n','\n');
  const yaml = read('ci');
  const checkouts = [...yaml.matchAll(/- uses: actions\/checkout@[^\n]+\n\s+with:\n\s+ref: (\S+)\n[\s\S]*?name: Verify bridge source checkout\n\s+run: ([^\n]+)/g)];
  assert.equal(checkouts.length, 12);
  for (const m of checkouts) { assert.equal(m[1], bridge.source_sha); assert.match(m[2], /git rev-parse HEAD/); }
  assert.ok(yaml.indexOf('bridge-publication.mjs preflight') < yaml.indexOf(`ref: ${bridge.source_sha}`));
  assert.match(yaml, /needs: pr_quality_gate/);
  assert.match(read('bridge-publication'), /uses: \.\/\.github\/workflows\/hardening\.yml/);
  assert.doesNotMatch(read('bridge-publication'), /source_sha:/);
  assert.match(read('hardening'), /branches: \[develop\]/);
});
