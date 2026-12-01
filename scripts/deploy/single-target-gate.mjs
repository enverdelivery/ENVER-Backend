// Review draft. The selected-host verifier is intentionally unavailable until qualified.
import {createHash} from 'node:crypto';
import {verifyRuntime, verifyChallenge, prequalificationManifest} from './selected-host-evidence.mjs';
// Review data only. Not selected by the live controller. A later gate must bind the
// external candidate/rollback approvals and window, plus reviewed host and document pins.
export const pendingRuntimeRelease = Object.freeze({
  status: 'BLOCKED_PENDING_QUALIFICATION',
  source: '5418a3c7b1731f6673bd580c61be2f3ea5390520',
  candidate: prequalificationManifest,
  previous: 'sha256:e1ce127a5651df1f2f34321a557967c8606b2ef9a2aa3cc6781395a6834288db',
  runtimeContract: 'runtime-010-media-v2', rolloutWindow: null, hostEvidencePins: null, deploymentDocumentPin: null,
});
export const release = Object.freeze({candidate: 'sha256:e1ce127a5651df1f2f34321a557967c8606b2ef9a2aa3cc6781395a6834288db', previous: 'sha256:ac7b477c501a96f36854a981a66a6532d94672e1a71fe1edcf44c29e7738e651', source: '83d75fa628e042a6004a9cf118265c6f8c3de787',
  approval: 'approved-candidate-46355527838-1', created: '2026-11-30T05:02:45.031Z', expires: '2026-12-07T05:02:45.031Z',
  config:'sha256:254a782e6c7a5c6cad6da43b2dd4be9dc788a1f51fae49cfec255508ce11ffc0',
  document:Object.freeze({name:'ENVER-Dev-ImageDeployment-v1',version:'1',hash:'dc29cfde4eee4a2de05c6a36e10f057ed5821f91ed469c54a6afcef568f8ab6f'}),
  candidateCutoff: Date.parse('2026-12-07T05:02:45.031Z'), rollbackCutoff: Date.parse('2026-12-01T20:01:00Z')});
const hex = /^[a-f0-9]{64}$/;
const fixedIds = Object.freeze({A:'i-0a66085b7b2411393', B:'i-00de11a3f3c1a8aa5'});
export function targetPlan(target, instances) {
  if (target !== 'A' && target !== 'B' || instances[target] !== fixedIds[target]) throw Error('TARGET_SCOPE');
  return Object.freeze({node:target, instance:fixedIds[target]});
}
export function assertTarget(state, node, instances) {
  const plan = targetPlan(state.target, instances);
  if (node !== plan.node || state.instance !== plan.instance || Object.keys(state.nodes).join() !== node) throw Error('TARGET_SCOPE');
  return plan.instance;
}
export function approvalId(a) { return a && `approved-candidate-${a.hardeningRun}-${a.hardeningAttempt}`; }
export function requireWindow(candidate, previous, now, reserveMs = 120 * 60_000) {
  const end = Math.min(Date.parse(candidate?.expiresAt), Date.parse(previous?.expiresAt), release.candidateCutoff, release.rollbackCutoff);
  if (candidate?.sha !== release.source || candidate?.manifestDigest !== release.candidate || previous?.manifestDigest !== release.previous ||
      approvalId(candidate) !== release.approval || candidate.createdAt !== release.created || candidate.expiresAt !== release.expires ||
      Date.parse(release.created) > now || !Number.isFinite(end) || !Number.isFinite(now) || !Number.isFinite(reserveMs) || reserveMs < 0 || now + reserveMs >= end) throw Error('APPROVAL_REFRESH_REQUIRED');
}
export function validChecks(checks) {
  const keys = ['digest','materializer','media','mount','service','health','alb','startup','attribution','route'];
  return checks && Object.keys(checks).length === keys.length && keys.every(k => checks[k] === (k === 'route' ? 401 : true));
}
export function sealPass(receipt) {
  return createHash('sha256').update(JSON.stringify(receipt)).digest('hex');
}
export function validAPass(receipt, expected, now) {
  const t = Date.parse(receipt?.completedAt);
  return expected.target === 'B' && expected.run !== expected.current && receipt?.schema === 1 &&
    receipt.repository === expected.repository && receipt.workflowSha === expected.workflowSha &&
    receipt.run === expected.run && receipt.attempt === '1' && receipt.target === 'A' && receipt.instance === fixedIds.A &&
    receipt.candidate === release.candidate && receipt.previous === release.previous &&
    hex.test(expected.documentHash) && receipt.documentHash === expected.documentHash &&
    receipt.source === release.source && receipt.approvalId === release.approval && receipt.documentName === release.document.name &&
    receipt.documentVersion === release.document.version && receipt.documentHash === release.document.hash && expected.receiptHash === sealPass(receipt) &&
    /^(?!0{32}$)[0-9a-f]{32}$/.test(receipt.trace ?? '') && /^[a-f0-9]{64}$/.test(receipt.proofSha256 ?? '') &&
    receipt.journal === 'EXACT_SELECTED_CONTAINER_MATCH' && receipt.presigns === 0 && now < Math.min(release.rollbackCutoff,release.candidateCutoff) &&
    receipt.status === 'PASS' && validChecks(receipt.checks) && Number.isFinite(t) && t <= now && now - t < 24 * 3600_000 && t < release.rollbackCutoff;
}
// No live collector is provided by this release role/fixed document. This interlock is not operator input.
export function hasSelectedHostVerifier() { return false; }
export async function selectedHostBaseline(s, readSelected) {
  if (typeof readSelected !== 'function') throw Error('SELECTED_HOST_VERIFIER_NOT_QUALIFIED');
  const pin = targetPlan(s.target, fixedIds);
  return verifyRuntime(pin, release.previous, await readSelected(pin,'baseline'));
}
export async function selectedHostChecks(s, manifest, mode, readSelected) {
  if (typeof readSelected !== 'function') throw Error('SELECTED_HOST_VERIFIER_NOT_QUALIFIED');
  const pin = targetPlan(s.target, fixedIds);
  if (mode === 'recovery' && manifest === release.previous) {
    const restored = verifyRuntime(pin, manifest, await readSelected(pin,mode));
    if (restored.config !== s.baseline?.config) throw Error('RECOVERY_CONFIG_CHANGED');
    return {restored:true};
  }
  if (mode !== 'forward' || manifest !== release.candidate) throw Error('VERIFIER_IMAGE_SCOPE');
  return verifyChallenge(pin, release, await readSelected(pin,mode));
}
