// Receipt verifier only. Does not send requests or trust arbitrary local/GitHub inputs as evidence.
import {createHash} from 'node:crypto';
const hex64=/^[a-f0-9]{64}$/;
const digest=/^sha256:[a-f0-9]{64}$/;
const trace=/^(?!0{32}$)[a-f0-9]{32}$/;
const tree='541fc5237a287c562ef4ac9be3acde4dfdd54ba1c5b7f21726cc8bfa200cc579';
const runtime='fabb7f3513639c16631f0bea6b97b6950dcdd3fa63f92d2c296e479e58c949e3';
const media=['enver-dev-media-926925605666','us-east-1','enver-dev-api-runtime',10,10];
const route='POST:/api/v1/media/presign';
const origin='https://d3htt8nzgp6ksn.cloudfront.net';
export const prequalificationManifest='sha256:d58d580c6a549b70d11267237c7dee4762710b1fe237f9dec3abe1fe5fca7bf0';
function check(ok, code){if(!ok) throw Error(code);}
function verifyIdentity(pin, manifest, e) {
  check(e.instance === pin.instance && e.manifest === manifest && digest.test(e.config ?? '') && hex64.test(e.container ?? '') &&
    /^[a-f0-9]{32}$/.test(e.boot ?? '') && Number.isSafeInteger(e.started) && e.started > 0, 'RUNTIME_IDENTITY');
  check(e.service === 'active' && e.health === 200 && e.healthClass === 'Healthy' && e.albInstance === pin.instance &&
    e.albPort === 8080 && e.albHealth === 'healthy' && e.startup === 'CLEAN', 'RUNTIME_READINESS');
  return {instance:e.instance, manifest:e.manifest, config:e.config, container:e.container, boot:e.boot, started:e.started};
}
export function verifyRuntime(pin, manifest, evidence) {
  const e=evidence ?? {};
  check(manifest !== prequalificationManifest, 'RELEASE_RUNTIME_CONTRACT_REQUIRED');
  const identity=verifyIdentity(pin,manifest,e);
  check(e.tree === tree && e.runtime === runtime && Array.isArray(e.media) && e.media.length === 5 &&
    media.every((value,i)=>e.media[i] === value) && e.readonly === true, 'RUNTIME_CONFIGURATION');
  return identity;
}

const prequal = Object.freeze({runtimeContract:'runtime-010-media-v2', MediaBucketNameExact:true, MediaRegionExact:true,
  MediaUploadSigningRoleExact:true, MediaMaxReservationsExact:true, MediaReservationWindowExact:true,
  mediaExpectedBucketOwnerPresent:true, rescuerEnrollmentPresent:true, rescuerEnrollmentEnabled:false,
  rescuerRulesVersionPresent:true, rescuerPolicyVersionPresent:true, rescuerMaxAttemptsPresent:true, rescuerWindowMinutesPresent:true});

// Local review only. Pins must come from separately qualified evidence, never from the observed receipt.
export function verifyPrequalificationRuntime(pin, manifest, evidence, approved) {
  const e=evidence ?? {};
  check(manifest === prequalificationManifest && approved?.manifest === manifest && digest.test(approved?.config ?? '') && hex64.test(approved?.tree ?? '') &&
    hex64.test(approved?.runtime ?? '') && approved.tree !== tree && approved.runtime !== runtime, 'RELEASE_RUNTIME_PINS_REQUIRED');
  const identity=verifyIdentity(pin,manifest,e);
  check(e.config === approved.config && e.tree === approved.tree && e.runtime === approved.runtime && e.readonly === true,
    'RUNTIME_CONFIGURATION');
  const projection=e.runtimeContractEvidence ?? {};
  check(Object.keys(projection).length === Object.keys(prequal).length &&
    Object.entries(prequal).every(([key,value])=>Object.hasOwn(projection,key)&&projection[key]===value), 'RELEASE_RUNTIME_CONTRACT');
  return identity;
}
export function verifyChallenge(pin, release, raw) {
  const {before,after,response,journal,requestAt,observedAt,deadline}=raw ?? {};
  const b=verifyRuntime(pin,release.candidate,before), a=verifyRuntime(pin,release.candidate,after);
  check(b.config === release.config && Object.keys(b).every(k=>b[k] === a[k]),'CONTAINER_DRIFT');
  check([requestAt,observedAt,deadline].every(Number.isSafeInteger) && requestAt >= b.started && observedAt >= requestAt &&
    observedAt < deadline && observedAt-requestAt <= 120000,'OBSERVATION_WINDOW');
  check(response?.origin === origin && response.route === route && response.attempts === 1 && response.status === 401 &&
    response.challenge === 'Bearer' && response.code === 'authentication_failed' && response.noStore === true &&
    response.unauthenticated === true && response.presigns === 0 && trace.test(response.trace ?? '') &&
    response.trace === response.problemTrace,'RESPONSE_CONTRACT');
  check(journal?.instance === pin.instance && journal.container === b.container && journal.boot === b.boot &&
    journal.complete === true && journal.afterPreRequestCursor === true && Array.isArray(journal.rows) && journal.rows.length <= 1024,'JOURNAL_SCOPE');
  const rows=journal.rows.filter(x=>x.trace === response.trace);
  check(rows.length === 1 && rows[0].event === 'media_ingress_challenge' && rows[0].route === route && rows[0].status === 401,'JOURNAL_MATCH');
  const checks={digest:true,materializer:true,media:true,mount:true,service:true,health:true,alb:true,startup:true,attribution:true,route:401};
  const safe={...b,trace:response.trace,requestAt,observedAt,checks};
  return {trace:safe.trace,checks,proofSha256:createHash('sha256').update(JSON.stringify(safe)).digest('hex')};
}
