import test from 'node:test';
import assert from 'node:assert/strict';
import {verifyPrequalificationRuntime, verifyRuntime} from '../deploy/selected-host-evidence.mjs';
import {pendingRuntimeRelease as draft, release, requireWindow, hasSelectedHostVerifier} from '../deploy/single-target-gate.mjs';

const pin = {instance:'i-test-fixture'};
const approved = {manifest:draft.candidate, config:'sha256:'+'c'.repeat(64), tree:'d'.repeat(64), runtime:'e'.repeat(64)};
const flags = {runtimeContract:'runtime-010-media-v2', MediaBucketNameExact:true, MediaRegionExact:true,
  MediaUploadSigningRoleExact:true, MediaMaxReservationsExact:true, MediaReservationWindowExact:true,
  mediaExpectedBucketOwnerPresent:true, rescuerEnrollmentPresent:true, rescuerEnrollmentEnabled:false,
  rescuerRulesVersionPresent:true, rescuerPolicyVersionPresent:true, rescuerMaxAttemptsPresent:true, rescuerWindowMinutesPresent:true};
const fixture = () => ({...approved, instance:pin.instance, container:'a'.repeat(64), boot:'b'.repeat(32), started:123,
  readonly:true, service:'active', health:200, healthClass:'Healthy', albInstance:pin.instance, albPort:8080, albHealth:'healthy', startup:'CLEAN',
  runtimeContractEvidence:{...flags}});

test('release prequalification requires approved hashes and accepts only sane disabled evidence', () => {
  const v=verifyPrequalificationRuntime(pin,draft.candidate,fixture(),approved);
  assert.equal(v.manifest,draft.candidate);
  assert.equal(Object.hasOwn(v,'runtimeContractEvidence'),false);
  assert.throws(()=>verifyPrequalificationRuntime(pin,draft.candidate,fixture(),draft.hostEvidencePins), /RELEASE_RUNTIME_PINS_REQUIRED/);
  assert.throws(()=>verifyPrequalificationRuntime(pin,draft.candidate,{...fixture(),runtime:'a'.repeat(64)},approved), /RUNTIME_CONFIGURATION/);
  assert.throws(()=>verifyPrequalificationRuntime(pin,draft.candidate,{...fixture(),readonly:false},approved), /RUNTIME_CONFIGURATION/);
});

test('legacy receipts, omitted flags, enabled 010 and extra values cannot prove this release', () => {
  assert.throws(()=>verifyRuntime(pin,draft.candidate,fixture()), /RELEASE_RUNTIME_CONTRACT_REQUIRED/);
  for (const key of Object.keys(flags)) {
    const v=fixture(); delete v.runtimeContractEvidence[key];
    assert.throws(()=>verifyPrequalificationRuntime(pin,draft.candidate,v,approved), /RELEASE_RUNTIME_CONTRACT/);
  }
  for (const changes of [{runtimeContract:'media-v1'}, {rescuerEnrollmentEnabled:true}, {rescuerEnrollmentEnabled:'false'}, {raw:'CANARY'}]) {
    const v=fixture(); Object.assign(v.runtimeContractEvidence,changes);
    assert.throws(()=>verifyPrequalificationRuntime(pin,draft.candidate,v,approved), /RELEASE_RUNTIME_CONTRACT/);
  }
});

test('draft is not an operational release or an approval window', () => {
  assert.equal(draft.previous,release.candidate);
  assert.notEqual(draft.candidate,release.candidate);
  assert.equal(draft.rolloutWindow,null);
  assert.equal(draft.hostEvidencePins,null);
  assert.equal(draft.deploymentDocumentPin,null);
  assert.equal(hasSelectedHostVerifier(),false);
  assert.throws(()=>requireWindow({sha:draft.source,manifestDigest:draft.candidate},{manifestDigest:draft.previous},Date.now()), /APPROVAL_REFRESH_REQUIRED/);
});
