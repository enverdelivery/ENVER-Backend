import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {Closed, policy, root, sha256} from '../ci/lib.mjs';
import {AWSPlane} from '../deploy/deploy.mjs';
import {evidenceArgs, verifyDocument as verifyHostEvidence} from '../deploy/host-evidence.mjs';
import {SessionBudget} from '../deploy/session-budget.mjs';
import {release} from '../deploy/single-target-gate.mjs';

const awsHash = 'dc29cfde4eee4a2de05c6a36e10f057ed5821f91ed469c54a6afcef568f8ab6f';
const hostName = 'ENVER-Dev-HostEvidence-v1';
const hostHash = '1278b0827ae7d0e609e8b35d2e1f33a66ee44a975d745e28ea558d27da0b2470';
const imagePath = path.join(root, 'scripts/deploy/ssm-document.json');
const hostPath = path.join(root, 'scripts/deploy/host-evidence-document.json');
const imageCheckout = fs.readFileSync(imagePath);
const hostCheckout = fs.readFileSync(hostPath);
// Undo only Git's CRLF checkout conversion for the offline fixtures, never for live responses.
function pinnedFixture(checkout, hash) {
  const bytes = Buffer.from(checkout.toString('utf8').replaceAll('\r\n', '\n'), 'utf8');
  assert.equal(sha256(bytes), hash);
  return bytes;
}
const imageBytes = pinnedFixture(imageCheckout, awsHash);
const imageContent = imageBytes.toString('utf8');
const expected = JSON.parse(imageContent);
const hostBytes = pinnedFixture(hostCheckout, hostHash);
const hostContent = hostBytes.toString('utf8');
const hostFixtureSource = hostCheckout.equals(hostBytes) ? undefined : hostBytes;
const blocked = {code: 'SSM_DOCUMENT_NOT_PINNED', state: 'BLOCKED'};

function fixture(t, source = imageBytes) {
  if (!imageCheckout.equals(source)) {
    const read = fs.readFileSync;
    t.mock.method(fs, 'readFileSync', (file, ...args) => file === imagePath ? source : read(file, ...args));
  }
  const responses = {
    'get-document': {Name: policy.aws.ssmDocument, DocumentVersion: policy.aws.ssmVersion,
      Status: 'Active', DocumentType: 'Command', DocumentFormat: 'JSON', Content: imageContent},
    'describe-document': {Document: {Name: policy.aws.ssmDocument, DocumentVersion: policy.aws.ssmVersion,
      Owner: policy.aws.account, Status: 'Active', DocumentType: 'Command', SchemaVersion: expected.schemaVersion,
      Hash: awsHash, HashType: 'Sha256', DefaultVersion: '1', LatestVersion: '1'}},
  };
  const state = {run: '1234', attempt: '1', target: 'A', instance: policy.aws.instances.A, nodes: {A: {}},
    deploymentId: '1234-1', previousDigest: release.previous};
  const plane = new AWSPlane(state), calls = [], errors = new Map();
  t.mock.method(plane, 'aws', (service, operation, args) => {
    calls.push({service, operation, args: [...args]});
    assert.equal(service, 'ssm');
    assert.ok(Object.hasOwn(responses, operation), 'Unexpected mocked operation; live AWS is never called');
    if (errors.has(operation)) throw errors.get(operation);
    return structuredClone(responses[operation]);
  });
  return {plane, state, calls, errors, responses, content: responses['get-document'], metadata: responses['describe-document'].Document};
}

test('valid content and DescribeDocument metadata accept only the explicit configured name/version, not default/latest', async t => {
  const f = fixture(t);
  assert.equal(policy.aws.ssmDocument, 'ENVER-Dev-ImageDeployment-v1');
  assert.equal(policy.aws.ssmVersion, '1');
  assert.equal(policy.aws.account, '926925605666');
  assert.equal(policy.aws.region, 'us-east-1');
  assert.equal(expected.schemaVersion, '2.2');
  assert.equal(Object.hasOwn(f.content, 'Hash'), false);
  assert.equal(Object.hasOwn(f.content, 'HashType'), false);
  await f.plane.document();
  const pinned = ['--name', policy.aws.ssmDocument, '--document-version', '1'];
  assert.deepEqual(f.calls, [
    {service: 'ssm', operation: 'get-document', args: [...pinned, '--document-format', 'JSON']},
    {service: 'ssm', operation: 'describe-document', args: pinned},
  ]);
  assert.equal(f.state.documentHash, awsHash);
  assert.equal(f.state.documentHash, sha256(imageContent));
});

const mutations = [
  ['missing Hash', f => { delete f.metadata.Hash; }],
  ['null Hash', f => { f.metadata.Hash = null; }],
  ['short hash', f => { f.metadata.Hash = 'b'.repeat(63); }],
  ['long hash', f => { f.metadata.Hash = 'b'.repeat(65); }],
  ['well-formed wrong ImageDeployment hash', f => { f.metadata.Hash = 'b'.repeat(64); }],
  ['HostEvidence hash substituted for ImageDeployment', f => { f.metadata.Hash = hostHash; }],
  ['uppercase hash', f => { f.metadata.Hash = awsHash.toUpperCase(); }],
  ['non-hex hash', f => { f.metadata.Hash = 'g'.repeat(64); }],
  ['hash with trailing newline', f => { f.metadata.Hash = awsHash + '\n'; }],
  ['non-string hash', f => { f.metadata.Hash = [awsHash]; }],
  ['wrong HashType', f => { f.metadata.HashType = 'Sha1'; }],
  ['missing HashType', f => { delete f.metadata.HashType; }],
  ['GetDocument version differs', f => { f.content.DocumentVersion = '2'; }],
  ['DescribeDocument version differs', f => { f.metadata.DocumentVersion = '2'; }],
  ['both responses agree on an unpinned version', f => { f.content.DocumentVersion = f.metadata.DocumentVersion = '2'; }],
  ['implicit default version', f => { f.content.DocumentVersion = f.metadata.DocumentVersion = '$DEFAULT'; }],
  ['implicit latest version', f => { f.content.DocumentVersion = f.metadata.DocumentVersion = '$LATEST'; }],
  ['different default version', f => { f.metadata.DefaultVersion = '9'; }],
  ['different latest version', f => { f.metadata.LatestVersion = '11'; }],
  ['missing GetDocument version', f => { delete f.content.DocumentVersion; }],
  ['missing DescribeDocument version', f => { delete f.metadata.DocumentVersion; }],
  ['GetDocument name mismatch', f => { f.content.Name = 'OtherDocument'; }],
  ['DescribeDocument name mismatch', f => { f.metadata.Name = 'OtherDocument'; }],
  ['both responses agree on another name', f => { f.content.Name = f.metadata.Name = 'OtherDocument'; }],
  ['owner/account mismatch', f => { f.metadata.Owner = '000000000000'; }],
  ['missing owner', f => { delete f.metadata.Owner; }],
  ['inactive GetDocument', f => { f.content.Status = 'Updating'; }],
  ['inactive DescribeDocument', f => { f.metadata.Status = 'Failed'; }],
  ['missing GetDocument status', f => { delete f.content.Status; }],
  ['missing DescribeDocument status', f => { delete f.metadata.Status; }],
  ['GetDocument type mismatch', f => { f.content.DocumentType = 'Automation'; }],
  ['DescribeDocument type mismatch', f => { f.metadata.DocumentType = 'Automation'; }],
  ['schema mismatch', f => { f.metadata.SchemaVersion = '1.2'; }],
  ['missing schema', f => { delete f.metadata.SchemaVersion; }],
  ['GetDocument format mismatch', f => { f.content.DocumentFormat = 'YAML'; }],
  ['missing content', f => { delete f.content.Content; }],
  ['non-string content', f => { f.content.Content = expected; }],
  ['content mismatch', f => { f.content.Content = JSON.stringify({...expected, description: 'different content'}); }],
  ['embedded command differs', f => {
    const changed = structuredClone(expected); changed.mainSteps[0].inputs.runCommand[0] += '\n# different command';
    f.content.Content = JSON.stringify(changed);
  }],
  ['content schema differs despite valid metadata', f => { f.content.Content = JSON.stringify({...expected, schemaVersion: '1.2'}); }],
  ['content parameters differ', f => { f.content.Content = JSON.stringify({...expected, parameters: {}}); }],
  ['null GetDocument response', f => { f.responses['get-document'] = null; }],
  ['unexpected GetDocument response', f => { f.responses['get-document'] = []; }],
  ['null DescribeDocument response', f => { f.responses['describe-document'] = null; }],
  ['missing Document metadata envelope', f => { f.responses['describe-document'] = {}; }],
  ['null Document metadata', f => { f.responses['describe-document'].Document = null; }],
  ['hash incorrectly supplied only by GetDocument', f => {
    f.content.Hash = awsHash; f.content.HashType = 'Sha256'; delete f.metadata.Hash;
  }],
];
for (const [name, mutate] of mutations) test(`${name}: BLOCKED, no documentHash retained and no execution`, async t => {
  const f = fixture(t); mutate(f);
  await assert.rejects(() => f.plane.document(), blocked);
  assert.equal(Object.hasOwn(f.state, 'documentHash'), false);
  assert.deepEqual(f.calls.map(c => c.operation), ['get-document', 'describe-document']);
});

test('malformed JSON content propagates failure without retaining a document hash', async t => {
  const f = fixture(t); f.content.Content = '{invalid json';
  await assert.rejects(() => f.plane.document(), SyntaxError);
  assert.equal(Object.hasOwn(f.state, 'documentHash'), false);
  assert.deepEqual(f.calls.map(c => c.operation), ['get-document', 'describe-document']);
});

test('local ImageDeployment source converted to CRLF is rejected before any SSM read', async t => {
  const f = fixture(t, Buffer.from(imageContent.replaceAll('\n', '\r\n')));
  await assert.rejects(() => f.plane.document(), {code: 'SSM_CUSTODIAN_PIN_MISMATCH', state: 'BLOCKED'});
  assert.equal(Object.hasOwn(f.state, 'documentHash'), false);
  assert.deepEqual(f.calls, []);
});

test('canonical equality cannot substitute for exact pinned ImageDeployment bytes', async t => {
  const f = fixture(t);
  f.content.Content = JSON.stringify(Object.fromEntries(Object.entries(expected).reverse()), null, 4) + '\n';
  assert.deepEqual(JSON.parse(f.content.Content), expected);
  await assert.rejects(() => f.plane.document(), {code: 'SSM_DOCUMENT_RAW_HASH_MISMATCH', state: 'BLOCKED'});
  assert.equal(Object.hasOwn(f.state, 'documentHash'), false);
  assert.deepEqual(f.calls.map(c => c.operation), ['get-document', 'describe-document']);
});

for (const operation of ['get-document', 'describe-document']) {
  for (const error of [new Closed('SYNTHETIC_AWS_READ_ERROR', 'BLOCKED'), new Error('unexpected synthetic AWS error')])
    test(`${operation} ${error.constructor.name} propagates unchanged, with no hash or execution`, async t => {
      const f = fixture(t); f.errors.set(operation, error);
      await assert.rejects(() => f.plane.document(), actual => actual === error);
      assert.equal(Object.hasOwn(f.state, 'documentHash'), false);
      assert.deepEqual(f.calls.map(c => c.operation), operation === 'get-document' ? ['get-document'] : ['get-document', 'describe-document']);
    });
}

test('DescribeDocument hash survives state serialization and is used unchanged by the later mocked SSM execution path', async t => {
  const f = fixture(t); await f.plane.document();
  const persisted = JSON.parse(JSON.stringify(f.state));
  assert.equal(persisted.documentHash, awsHash);
  const plane = new AWSPlane(persisted), calls = [];
  // A fully mocked transport/reconcile: no AWS CLI, SSM command or remote operation occurs.
  t.mock.method(plane, 'aws', (service, operation, args) => {
    calls.push({service, operation, args});
    return {Command: {CommandId: '00000000-0000-0000-0000-000000000001', DocumentName: policy.aws.ssmDocument, InstanceIds: [policy.aws.instances.A]}};
  });
  t.mock.method(plane, 'reconcile', async () => ({Status: 'Success', ResponseCode: 0, StandardErrorContent: '',
    StandardOutputContent: JSON.stringify({schema: 1, instance: policy.aws.instances.A, operation: 'snapshot', status: 'PASS'})}));
  const now = Date.parse('2026-11-30T21:00:00Z');
  const budget = new SessionBudget(now, {wall: () => now, mono: () => 0});
  await plane.remote('A', 'snapshot', release.previous, budget.preflight().slot('SNAPSHOT', 105));
  assert.equal(calls.length, 1);
  assert.equal(calls[0].service, 'ssm'); assert.equal(calls[0].operation, 'send-command');
  const value = flag => calls[0].args[calls[0].args.indexOf(flag) + 1];
  assert.equal(value('--document-name'), policy.aws.ssmDocument);
  assert.equal(value('--document-version'), policy.aws.ssmVersion);
  assert.equal(value('--document-hash'), awsHash);
  assert.equal(value('--document-hash-type'), 'Sha256');
  assert.equal(value('--instance-ids'), policy.aws.instances.A);
  assert.deepEqual(JSON.parse(value('--parameters')).DeploymentId, ['1234-1']);
});

function hostFixture() {
  const content = {Name: hostName, DocumentVersion: '1', Status: 'Active', DocumentType: 'Command', DocumentFormat: 'JSON', Content: hostContent};
  const metadata = {Name: hostName, DocumentVersion: '1', DefaultVersion: '1', LatestVersion: '1',
    Owner: '926925605666', Status: 'Active', DocumentType: 'Command', HashType: 'Sha256', Hash: hostHash};
  const responses = {'get-document': content, 'describe-document': {Document: metadata}}, calls = [];
  const aws = (service, operation, args) => {
    calls.push({service, operation, args});
    assert.equal(service, 'ssm');
    assert.ok(Object.hasOwn(responses, operation), 'Unexpected mocked operation');
    return structuredClone(responses[operation]);
  };
  return {content, metadata, calls, aws};
}
const hostReadCalls = [
  {service: 'ssm', operation: 'get-document', args: ['--name', hostName, '--document-version', '1', '--document-format', 'JSON']},
  {service: 'ssm', operation: 'describe-document', args: ['--name', hostName, '--document-version', '1']},
];
test('HostEvidence requires exact qualified local/live bytes and pins only the selected instance', () => {
  const f = hostFixture();
  assert.equal(hostBytes.length, 17294);
  assert.equal(sha256(hostBytes), hostHash);
  assert.equal(verifyHostEvidence(f.aws, hostFixtureSource), true);
  assert.deepEqual(f.calls, hostReadCalls);
  assert.deepEqual(evidenceArgs({instance: policy.aws.instances.A, digest: release.previous}),
    ['--document-name', hostName, '--document-version', '1', '--document-hash', hostHash, '--document-hash-type', 'Sha256',
      '--instance-ids', policy.aws.instances.A, '--parameters', JSON.stringify({ExpectedInstanceId: [policy.aws.instances.A],
        ExpectedImageDigest: [release.previous], ExpectedTraceId: ['NONE'], RequestStartUtc: ['NONE']}), '--timeout-seconds', '30']);
});
test('local HostEvidence source converted to CRLF is rejected before any SSM read', () => {
  const f = hostFixture();
  assert.throws(() => verifyHostEvidence(f.aws, Buffer.from(hostContent.replaceAll('\n', '\r\n'))), {message: 'HOST_EVIDENCE_LOCAL_HASH'});
  assert.deepEqual(f.calls, []);
});
for (const [name, mutate] of [
  ['well-formed wrong HostEvidence hash', f => { f.metadata.Hash = 'b'.repeat(64); }],
  ['ImageDeployment hash substituted for HostEvidence', f => { f.metadata.Hash = awsHash; }],
  ['another document even with the correct hash', f => { f.content.Name = f.metadata.Name = 'OtherDocument'; }],
  ['unexpected version even if both responses agree', f => { f.content.DocumentVersion = f.metadata.DocumentVersion = '2'; }],
  ['no pinned metadata hash', f => { delete f.metadata.Hash; }],
  ['exact content missing the terminal LF', f => { f.content.Content = hostContent.slice(0, -1); }],
]) test(`HostEvidence rejects ${name} without sending commands`, () => {
  const f = hostFixture(); mutate(f);
  assert.throws(() => verifyHostEvidence(f.aws, hostFixtureSource), {message: 'HOST_EVIDENCE_LIVE_PIN'});
  assert.deepEqual(f.calls, hostReadCalls);
});
