import {createHash} from 'node:crypto';
import {request} from 'node:https';
import {readFileSync} from 'node:fs';
import {evidencePin as p} from './host-evidence-pin.mjs';
import {release} from './single-target-gate.mjs';
import {BudgetExceeded, seconds as time} from './session-budget.mjs';

export {p as evidencePin};
const host=Object.freeze({'i-0a66085b7b2411393':'ip-10-20-0-63.ec2.internal','i-00de11a3f3c1a8aa5':'ip-10-20-1-99.ec2.internal'});
const origin='d3htt8nzgp6ksn.cloudfront.net', route='/api/v1/media/presign';
const trace=/^(?!0{32}$)[0-9a-f]{32}$/u, hex=/^[0-9a-f]{64}$/u;
const uuid=/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const runtime='fabb7f3513639c16631f0bea6b97b6950dcdd3fa63f92d2c296e479e58c949e3';
const tree='541fc5237a287c562ef4ac9be3acde4dfdd54ba1c5b7f21726cc8bfa200cc579';
const oldConfig='sha256:d5c0310a27d9953e203470ba357905f657daebd81db3998d922dbb7e853144d0';
const media=['MediaBucketNameExact','MediaRegionExact','MediaUploadSigningRoleExact','MediaMaxReservationsExact','MediaReservationWindowExact'];
const allowed=['instanceId','hostname','timestampUtc','serviceActive','containerId','runningImageDigest','runtimeFileSha256','runtimeMountReadOnly','materializerSha256',...media,
  'localHealthStatus','startupClassification','traceFound','traceStatusCode','traceRouteMatch'].sort().join('|');
const digest=x=>createHash('sha256').update(x).digest('hex');
const matches=(v,pattern)=>typeof v==='string'&&pattern.test(v);
const need=(x,code)=>{if(!x)throw Error(code);};
const canonical=x=>JSON.stringify(Object.fromEntries(Object.keys(x).sort().map(k=>[k,x[k]])));
function timestamp(v){const n=Date.parse(v);need(typeof v==='string'&&Number.isFinite(n)&&new Date(n).toISOString()===v,'EVIDENCE_UTC');return n;}

export function verifyDocument(aws, expected=readFileSync(new URL('./host-evidence-document.json',import.meta.url))) {
  need(digest(expected)===p.hash,'HOST_EVIDENCE_LOCAL_HASH');
  const pin=['--name',p.name,'--document-version',p.version];
  const a=aws('ssm','get-document',[...pin,'--document-format','JSON']);
  const d=aws('ssm','describe-document',pin)?.Document;
  need(a?.Name===p.name&&a.DocumentVersion===p.version&&a.Status==='Active'&&a.DocumentType==='Command'&&a.DocumentFormat==='JSON'&&
       typeof a.Content==='string'&&Buffer.from(a.Content,'utf8').equals(expected)&&d?.Name===p.name&&d.Owner===p.owner&&d.DocumentVersion===p.version&&
       d.DefaultVersion===p.version&&d.LatestVersion===p.version&&d.Status==='Active'&&d.DocumentType==='Command'&&d.HashType==='Sha256'&&d.Hash===p.hash,
       'HOST_EVIDENCE_LIVE_PIN');
  return true;
}

export function evidenceArgs(scope, challenge) {
  need(Object.hasOwn(host,scope.instance)&&[release.candidate,release.previous].includes(scope.digest),'HOST_EVIDENCE_SCOPE');
  need(!!challenge===(scope.digest===release.candidate),'HOST_EVIDENCE_TRACE_MODE');
  if(challenge) {
    need(scope.digest===release.candidate&&matches(challenge.trace,trace),'HOST_EVIDENCE_TRACE');
    timestamp(challenge.startUtc);
  }
  const params={ExpectedInstanceId:[scope.instance],ExpectedImageDigest:[scope.digest],ExpectedTraceId:[challenge?.trace??'NONE'],RequestStartUtc:[challenge?.startUtc??'NONE']};
  return ['--document-name',p.name,'--document-version',p.version,'--document-hash',p.hash,'--document-hash-type','Sha256',
          '--instance-ids',scope.instance,'--parameters',JSON.stringify(params),'--timeout-seconds','30'];
}

export function checkedInvocation(r, id, scope, challenge, notBefore, now) {
  need(r?.CommandId===id&&r.InstanceId===scope.instance&&r.DocumentName===p.name&&r.DocumentVersion===p.version&&r.PluginName==='EnverFixedHostEvidence'&&
       r.Status==='Success'&&r.ResponseCode===0&&r.StandardErrorContent===''&&r.StandardOutputUrl===''&&r.StandardErrorUrl===''&&
       typeof r.StandardOutputContent==='string'&&Buffer.byteLength(r.StandardOutputContent)<=2048,'HOST_EVIDENCE_RESULT');
  const raw=r.StandardOutputContent.trim();let v;
  try{v=JSON.parse(raw);}catch{throw Error('HOST_EVIDENCE_SCHEMA');}
  need(v&&Object.keys(v).sort().join('|')===allowed&&raw===canonical(v),'HOST_EVIDENCE_SCHEMA');
  const observed=timestamp(v.timestampUtc);
  need(Object.hasOwn(host,scope.instance)&&v.instanceId===scope.instance&&v.hostname===host[scope.instance]&&matches(v.containerId,hex)&&
    v.runningImageDigest===scope.digest&&v.runtimeFileSha256===runtime&&v.runtimeMountReadOnly===true&&v.materializerSha256===tree&&
    v.serviceActive===true&&v.localHealthStatus===200&&v.startupClassification==='PASS'&&media.every(k=>v[k]===true)&&
    v.traceFound===!!challenge&&v.traceRouteMatch===!!challenge&&v.traceStatusCode===(challenge?401:null)&&
    observed>=notBefore&&observed<=now&&(!challenge||observed>=timestamp(challenge.startUtc)),'HOST_EVIDENCE_BINDING');
  return v;
}

export function checkChallenge(response) {
  need(response.status===401&&response.headers['www-authenticate']==='Bearer'&&response.headers['cache-control']==='no-store'&&
    /^application\/problem\+json(?:;\s*charset=utf-8)?$/iu.test(response.headers['content-type']??'')&&
    !Object.hasOwn(response.headers,'set-cookie')&&!Object.hasOwn(response.headers,'location'),'TRUSTED_INGRESS_RESPONSE');
  const id=response.headers['x-correlation-id'];let payload;
  try{payload=JSON.parse(new TextDecoder('utf-8',{fatal:true}).decode(response.body));}catch{throw Error('TRUSTED_INGRESS_JSON');}
  need(matches(id,trace)&&payload?.status===401&&payload.code==='authentication_failed'&&payload.traceId===id&&
    Object.keys(payload).every(k=>['type','title','status','detail','traceId','code'].includes(k)),'TRUSTED_INGRESS_CHALLENGE');
  return {trace:id,startUtc:response.startUtc};
}

// One TLS POST, no redirects, retry, authentication, cookies, correlation or trust headers.
function postChallenge(timeout=8000) {
  return new Promise((resolve,reject)=>{
    const startUtc=new Date().toISOString();
    const signal=AbortSignal.timeout(timeout);
    const r=request({hostname:origin,path:route,port:443,method:'POST',agent:false,rejectUnauthorized:true,signal,
      headers:{'Content-Type':'application/json','Content-Length':2,'Accept':'application/problem+json','Accept-Encoding':'identity'}},res=>{
      const fail=()=>reject(Error('TRUSTED_INGRESS_IO'));
      const chunks=[];let len=0;
      res.on('error',fail);res.on('aborted',fail);
      if(res.statusCode!==401){res.destroy();return fail();}
      res.on('data',c=>{len+=c.length;if(len>4096){res.destroy();return fail();}chunks.push(c);});
      res.on('end',()=>resolve({status:res.statusCode,headers:res.headers,body:Buffer.concat(chunks),startUtc}));
    });
    r.on('error',()=>reject(Error('TRUSTED_INGRESS_IO')));
    r.end('{}');
  });
}

export function makeEvidence(plane,state,{clock=Date.now,probe=postChallenge}={}){
  let probed=false;
  const aws=plane.aws.bind(plane), scopeCheck=q=>need(q.node===state.target&&q.instance===state.instance&&q.deployment===state.deploymentId&&
    state.evidenceDocumentHash===p.hash,'HOST_EVIDENCE_TRANSACTION');
  async function get(q,challenge,stage){
    scopeCheck(q);
    const start=clock();
    const saved=state.nodes[q.node];
    stage.timeout();
    saved.hostEvidenceCommand={id:null,mode:challenge?'CANDIDATE_TRACE':'OLD_NO_TRACE',state:'SUBMISSION_UNCONFIRMED'};
    (saved.evidenceReceipts??=[]).push(saved.hostEvidenceCommand);
    plane.persist?.(state);
    // read-only carrier: one send, never retry SendCommand on any ambiguity.
    const a=aws('ssm','send-command',evidenceArgs(q,challenge),stage)?.Command;
    if(matches(a?.CommandId,uuid)) saved.hostEvidenceCommand.id=a.CommandId;
    saved.hostEvidenceCommand.state='DISPATCH_SCOPE_UNVERIFIED';plane.persist?.(state);
    need(a?.DocumentName===p.name&&a.DocumentVersion===p.version&&a.InstanceIds?.length===1&&a.InstanceIds[0]===q.instance&&matches(a.CommandId,uuid),'HOST_EVIDENCE_DISPATCH');
    saved.hostEvidenceCommand.state='DISPATCHED';plane.persist?.(state);
    while(stage.open()) {
      let r;
      try{r=aws('ssm','get-command-invocation',['--command-id',a.CommandId,'--instance-id',q.instance,'--plugin-name','EnverFixedHostEvidence'],stage);}
      catch(error){if(error instanceof BudgetExceeded) break;await stage.pause(2000);continue;}
      need(r?.InstanceId===q.instance&&r.CommandId===a.CommandId,'HOST_EVIDENCE_WRONG_INVOCATION');
      if(['Pending','InProgress','Delayed','Cancelling'].includes(r.Status)){
        saved.hostEvidenceCommand.state=r.Status;await stage.pause(2000);continue;
      }
      stage.check();
      const v=checkedInvocation(r,a.CommandId,q,challenge,start,clock());
      saved.hostEvidenceCommand.state='SUCCESS_VERIFIED';plane.persist?.(state);return v;
    }
    throw new BudgetExceeded(stage.name);
  }
  async function old(q,recovering){
    const v=await get(q,null,q.stage.slot(recovering?'OLD_EVIDENCE':'BASELINE_EVIDENCE',time.hostEvidence,recovering));
    await plane.targets([q.node],q.stage.slot(recovering?'OLD_ALB':'BASELINE_ALB',recovering?time.terminalAlb:time.baselineAlb,recovering));
    // verifyRuntime only consumes safe projections. OCI config is pinned in the fixed collector;
    // started/boot are not exported per the output contract. R14 uses the explicit readback below.
    return {instance:q.instance,manifest:v.runningImageDigest,config:oldConfig,container:v.containerId,runtime:v.runtimeFileSha256,tree:v.materializerSha256,
      media:5,readonly:v.runtimeMountReadOnly,service:v.serviceActive,health:v.localHealthStatus,alb:true,startup:v.startupClassification};
  }
  return {baseline:q=>old(q,false),recovery:q=>old(q,true),checks:async q=>{
    scopeCheck(q);
    need(q.digest===release.candidate&&!probed,'HOST_EVIDENCE_PROBE_SCOPE');
    probed=true;
    const challengeStage=q.stage.slot('CHALLENGE',time.challenge,true);
    const challenge=checkChallenge(await probe(challengeStage.timeout(8000)));
    challengeStage.check();
    need(timestamp(challenge.startUtc)>=q.started,'HOST_EVIDENCE_REQUEST_ORDER');
    const after=await get(q,challenge,q.stage.slot('CANDIDATE_EVIDENCE',time.hostEvidence,true));
    await plane.targets([q.node],q.stage.slot('CANDIDATE_ALB',time.candidateAlb,true));
    return {instance:q.instance,deployment:q.deployment,manifest:after.runningImageDigest,config:release.config,
      checks:{digest:true,materializer:true,media:true,mount:true,service:true,health:true,alb:true,startup:true,attribution:true,route:401},
      trace:challenge.trace,proofSha256:digest(JSON.stringify({after,challenge,deployment:q.deployment,hostEvidence:p.hash})),
      journal:'EXACT_SELECTED_CONTAINER_MATCH',presigns:0,uploads:0};
  }};
}
