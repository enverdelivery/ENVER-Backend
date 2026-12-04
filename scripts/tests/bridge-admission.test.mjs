import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import {bridgeApprovalPin as pin, validateBridgeApproval, admitBridgeInstallation} from '../deploy/bridge-admission.mjs';
import {validateApproval} from '../deploy/candidates.mjs';

const now = Date.parse('2026-12-04T06:56:27Z');
const ci = '18edd36fa74006f9b2db671390b6816726f6f313c322b584d5330bd685210817';
const hardening = 'e3c6926f998a0fc07a9db8ce65d3e0cc191e038d685da71b0dcea17fd2b357dd';
const approval = {...pin, evidenceHashes:{ci,hardening}, securityResults:['verify_candidate','codeql','container_scan'].map(control => ({control,state:'PASS'}))};

test('exact bridge approval is accepted during its window, not before or at expiry', () => {
  assert.equal(validateBridgeApproval(approval,now),approval);
  for (const t of [Date.parse(pin.createdAt)-1, Date.parse(pin.expiresAt), NaN])
    assert.throws(() => validateBridgeApproval(approval,t), /BRIDGE_APPROVAL_WINDOW/);
  assert.throws(() => validateBridgeApproval({...approval,expiresAt:'2027-01-01T00:00:00Z'},now), /BRIDGE_APPROVAL_PIN/);
});

for (const [field, value] of Object.entries({source_sha:'a'.repeat(40), sha:'b'.repeat(40),
  source_ref:'refs/heads/chore/another-bridge', manifestDigest:`sha256:${'e'.repeat(64)}`, candidate_digest:`sha256:${'f'.repeat(64)}`,
  ci_run_id:'42', ciRun:'42', ci_attempt:'2', ciAttempt:'2', hardening_run_id:'43', hardeningRun:'43', hardening_attempt:'2',
  classification:'normal', tag:'latest', branch:'develop', control_sha:'a'.repeat(40), control_ref:'refs/heads/develop'})) {
  test(`rejects mismatched ${field}`, () => assert.throws(() => validateBridgeApproval({...approval,[field]:value},now), /BRIDGE_APPROVAL_PIN/));
}

test('normal develop admission stays unchanged and rejects bridge even with a forged develop branch', () => {
  assert.throws(() => validateApproval(approval,now), /APPROVAL_SOURCE/);
  assert.throws(() => validateApproval({...approval,branch:'develop'},now), /APPROVAL_SOURCE/);
  const {classification, ...normal} = approval;
  assert.equal(validateApproval({...normal,branch:'develop'},now).branch, 'develop');
});

function fixture(change = {}) {
  const repo = {full_name:pin.repository};
  const api = {
    async artifact(run,name) {
      if (name.startsWith('approved-candidate')) {
        assert.equal(run,pin.hardeningRun);
        assert.equal(name,'approved-candidate-47283982687-1');
        return {id:15816711612,name,expired:false,digest:'sha256:7daf9a0f036ec5a7b82ef1c1eaf15759015b9dd083e6278a28461192a1f6d1f1',...change.artifact};
      }
      return {name};
    },
    async request(url) {
      const id = url.split('/').at(-1);
      assert.ok([pin.ciRun,pin.hardeningRun].includes(id));
      return {id, repository:repo, head_repository:repo, path:`.github/workflows/${id === pin.ciRun ? 'ci' : 'bridge-publication'}.yml`,
        head_branch:'main', head_sha:pin.control_sha, event:'workflow_dispatch', status:'completed', conclusion:'success', run_attempt:1,...change.run};
    },
    async pages(url,key) {
      assert.equal(url,`/repos/${pin.repository}/actions/runs/${pin.hardeningRun}/attempts/1/jobs`);
      assert.equal(key,'jobs');
      return ['Hardening Gate','Publish Approved Candidate'].map(name => ({name:`harden_and_publish / ${name}`,status:'completed',conclusion:'success',...change.job}));
    },
  };
  async function read(_api, artifact, filename) {
    if (filename === 'approved.json') return {value:approval};
    const common = {repository:pin.repository, sha:pin.sha, policyHash:pin.policyHash};
    if (filename === 'ci-report.json') {
      assert.equal(artifact.name,`ci-report-${pin.ciRun}-1`);
      return {hash:ci,value:{...common,run:pin.ciRun,attempt:'1',approved:true}};
    }
    if (filename === 'hardening-report.json') {
      assert.equal(artifact.name,`hardening-report-${pin.hardeningRun}-1`);
      return {hash:hardening,value:{...common,run:pin.hardeningRun,attempt:'1',workflowSha:pin.workflowSha,ciApproved:true,ciReportHash:ci,
        candidate:{sha:pin.sha,run:pin.ciRun,attempt:'1',manifestDigest:pin.manifestDigest,artifactHash:pin.artifactHash}}};
    }
    assert.equal(artifact.name,`bridge-ci-${pin.ciRun}-1`);
    return {value:{...pin,artifact_hash:pin.artifactHash,ci_report_hash:ci,...change.sealed}};
  }
  return (target='A',mode='bridge-installation') => admitBridgeInstallation({target,mode},api,now,read);
}

test('both exact hosts can preflight; output cannot authorize changes or qualify final rollback', async () => {
  for (const [target,instance] of [['A','i-0a66085b7b2411393'],['B','i-00de11a3f3c1a8aa5']]) {
    const result = await fixture()(target);
    assert.equal(result.instance,instance);
    assert.equal(result.expectedPrevious,'sha256:779b5c3f3025732c9e88e1f6180197027b6e9141fef94959e02deefa8a1e20af');
    assert.equal(result.executionAuthorized,false);
  }
  for (const mode of ['normal','final-rollback']) await assert.rejects(fixture()('A',mode), /BRIDGE_USAGE/);
  await assert.rejects(fixture()('both'), /BRIDGE_USAGE/);
});

test('rejects substituted archive, control run, jobs or CI binding', async () => {
  for (const [change,error] of [[{artifact:{id:42}}, /BRIDGE_APPROVAL_ARTIFACT/], [{artifact:{digest:'wrong'}}, /BRIDGE_APPROVAL_ARTIFACT/],
    [{run:{event:'pull_request'}}, /BRIDGE_RUN_PIN/], [{run:{head_sha:pin.sha}}, /BRIDGE_RUN_PIN/],
    [{job:{conclusion:'skipped'}}, /BRIDGE_PUBLICATION_JOBS/], [{sealed:{candidate_digest:'wrong'}}, /BRIDGE_REPORT_BINDING/]])
    await assert.rejects(fixture(change)(),error);
});

test('controller admission returns before the regular deploy path and is not exposed as a live workflow input', () => {
  const controller = fs.readFileSync(new URL('../deploy/deploy.mjs',import.meta.url),'utf8');
  const admission = controller.slice(controller.indexOf("if (phase === 'bridge_admission')"),controller.indexOf('  configured();',controller.indexOf('async function execute')));
  assert.match(admission,/validateDispatch\(\)/);
  assert.match(admission,/admitBridgeInstallation/);
  assert.match(admission,/return;/);
  assert.doesNotMatch(admission,/AWSPlane|sameRun|resolve\(/);
  assert.doesNotMatch(fs.readFileSync(new URL('../../.github/workflows/deploy-dev.yml',import.meta.url),'utf8'), /bridge_admission|bridge-installation/);
});
