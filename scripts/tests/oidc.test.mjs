import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

const read = file => fs.readFileSync(new URL(`../../${file}`, import.meta.url), 'utf8');
const prefix = 'repo:enverdelivery@350055774/ENVER-Backend@1445184810:environment:';
const workflow = ':workflow_ref:enverdelivery/ENVER-Backend/.github/workflows/';
const bridgeSubject = `${prefix}bridge-publication${workflow}bridge-publication.yml@refs/heads/main:event_name:workflow_dispatch`;

test('publisher trust preserves both develop subjects and adds only the exact bridge subject', () => {
  const trust = JSON.parse(read('scripts/deploy/iam/publisher-trust.json'));
  assert.equal(trust.Statement.length, 1);
  const [statement] = trust.Statement;
  assert.equal(statement.Effect, 'Allow');
  assert.equal(statement.Action, 'sts:AssumeRoleWithWebIdentity');
  assert.deepEqual(statement.Principal, {Federated:'arn:aws:iam::926925605666:oidc-provider/token.actions.githubusercontent.com'});
  assert.deepEqual(statement.Condition, {StringEquals:{'token.actions.githubusercontent.com:aud':'sts.amazonaws.com',
    'token.actions.githubusercontent.com:sub':[
      ...['push','workflow_dispatch'].map(e => `${prefix}development${workflow}hardening.yml@refs/heads/develop:event_name:${e}`), bridgeSubject]}});
  assert.doesNotMatch(JSON.stringify(trust), /\*/);
  const subjects = statement.Condition.StringEquals['token.actions.githubusercontent.com:sub'];
  for (const wrong of [bridgeSubject.replace(':bridge-publication:', ':development:'),
    bridgeSubject.replace('bridge-publication.yml', 'hardening.yml'), bridgeSubject.replace('heads/main', 'heads/develop'),
    bridgeSubject.replace('heads/main', 'tags/main'), bridgeSubject.replace('workflow_dispatch', 'pull_request'),
    bridgeSubject.replace('ENVER-Backend@1445184810', 'ENVER-Backend@1')]) assert.ok(!subjects.includes(wrong));
});

test('CI and bridge checkout in Hardening have no AWS credentials; only publication requests OIDC', () => {
  const ci = read('.github/workflows/ci.yml'), hardening = read('.github/workflows/hardening.yml');
  assert.doesNotMatch(ci, /id-token:|configure-aws-credentials|AWS_ACCESS_KEY_ID|AWS_SECRET_ACCESS_KEY|ECR_LOGIN/);
  const [unprivileged, publisher] = hardening.split(/^  publish_candidate:/m);
  assert.doesNotMatch(unprivileged, /id-token:|configure-aws-credentials/);
  assert.match(publisher, /environment:.*'bridge-publication'.*'development'/);
  assert.match(publisher, /github\.workflow_ref == 'enverdelivery\/ENVER-Backend\/\.github\/workflows\/bridge-publication\.yml@refs\/heads\/main'/);
  assert.match(publisher, /id-token: write/);
  assert.ok(publisher.indexOf('publisher_preflight') < publisher.indexOf('configure-aws-credentials'));
  assert.doesNotMatch(publisher, /ref:.*verify_candidate\.outputs\.sha/);
});
