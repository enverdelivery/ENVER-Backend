import {approvalId, assertTarget, requireWindow, release, sealPass, validChecks} from './single-target-gate.mjs';
import {verifyChallenge} from './selected-host-evidence.mjs';
import {evidencePin} from './host-evidence-pin.mjs';
import {SessionBudget, seconds as time, latestFinalize, latestRestore} from './session-budget.mjs';

const hex=/^[0-9a-f]{64}$/u;
const trace=/^(?!0{32}$)[0-9a-f]{32}$/u;
const commands=['deploy','verify','finalize','restore'];
const oldConfig='sha256:d5c0310a27d9953e203470ba357905f657daebd81db3998d922dbb7e853144d0';
function need(ok,code){if(!ok)throw Error(code);}

export function devChallenge(scope,bundle){
  const {before,after,journal,requestAt,response}=bundle??{};
  need(before?.instance===scope.instance&&after?.instance===scope.instance&&
    before.started>=scope.started&&requestAt>=before.started&&
    journal?.instance===scope.instance&&journal?.container===before.container&&
    journal?.rows?.length===1&&Number.isSafeInteger(journal.rows[0].at)&&journal.rows[0].at>=requestAt&&
    journal.rows[0].at<=bundle.observedAt&&response?.uploads===0,'DEV_EXACT_HOST_BINDING');
  const proof=verifyChallenge({instance:scope.instance},release,bundle);
  return {...proof,instance:scope.instance,deployment:scope.deployment,manifest:after.manifest,config:after.config,
    journal:'EXACT_SELECTED_CONTAINER_MATCH',presigns:0,uploads:0};
}

// One selected host and the original GitHub run/attempt. Each adapter must keep this scope.
// No ACK/terminal-state inference from a shared 401 or a subsequent command on another host.
export async function sameRun(s, io, instances) {
  const node=s.target, instance=assertTarget(s,node,instances);
  const deployment=`${s.run}-${s.attempt}`;
  need(typeof s.run==='string'&&/^[1-9][0-9]{0,19}$/u.test(s.run)&&s.attempt==='1'&&
    s.deploymentId===deployment&&s.previousDigest===release.previous&&s.documentHash===release.document.hash&&s.evidenceDocumentHash===evidencePin.hash,'DEPLOYMENT_BINDING');
  need(node==='A'||s.hostAPass,'SEALED_FINALIZED_A_REQUIRED');
  const saved=s.nodes[node];
  need(!saved.attempted&&!saved.uncertain&&!saved.restoreIntent,'EXISTING_TRANSACTION_NO_REDISPATCH');
  const budget=io.budget??new SessionBudget(io.now(),{wall:io.now,mono:()=>0});
  const fixed=async (op,digest,stage)=>{
    need(commands.includes(op)||op==='snapshot','OPERATION_SCOPE');
    stage.check();
    const ack=await io.fixed({node,instance,deployment,op,digest,stage});
    need(ack?.instance===instance&&ack.operation===op&&ack.digest===digest,'FIXED_RECEIPT_SCOPE');
    stage.check();
    return ack;
  };
  const scope={node,instance,deployment};
  // Establish selected independent baseline before any snapshot and before deploy.
  requireWindow(s.candidate,s.rollbackApproval,io.now());
  function oldReadback(v) {
    need(v?.instance===instance&&v.manifest===release.previous&&v.config===oldConfig&&hex.test(v.container??'')&&
      v.runtime==='fabb7f3513639c16631f0bea6b97b6950dcdd3fa63f92d2c296e479e58c949e3'&&
      v.tree==='541fc5237a287c562ef4ac9be3acde4dfdd54ba1c5b7f21726cc8bfa200cc579'&&
      v.media===5&&v.readonly===true&&v.service===true&&v.health===200&&v.alb===true&&v.startup==='PASS','OLD_BASELINE_NOT_QUALIFIED');
    return v;
  }
  const preflight=budget.preflight();
  const old=oldReadback(await io.baseline({...scope,digest:release.previous,stage:preflight}));
  const verifyRecovery=async stage=>{
    const v=oldReadback(await io.recovery({...scope,digest:release.previous,old,stage}));
    need(v.config===old.config&&v.runtime===old.runtime&&v.tree===old.tree,'OLD_RUNTIME_READBACK_REQUIRED');
  };
  const snapshot=await fixed('snapshot',release.previous,preflight.slot('SNAPSHOT',time.snapshot));
  need(snapshot.recoveryRequired===false,'RECOVERY_ALREADY_REQUIRED');
  requireWindow(s.candidate,s.rollbackApproval,io.now());
  preflight.check();
  const deployStage=budget.forward('DEPLOY',time.deploy);
  const started=io.now();
  saved.attempted=true; io.persist(s);
  let finalAttempt=false;
  try {
    await fixed('deploy',release.candidate,deployStage);
    // The fixed verify holds the same lock as restore; do not issue it unless its full
    // delivery/execution/receipt slot fits before the last safe restore start.
    await fixed('verify',release.candidate,budget.forward('CANDIDATE_VERIFY',time.candidateVerify));
    const candidateStage=budget.forward('CANDIDATE_CHECKS',time.candidateChecks);
    const v=await io.checks({...scope,digest:release.candidate,started,stage:candidateStage});
    candidateStage.check();
    need(v?.instance===instance&&v.deployment===deployment&&v.manifest===release.candidate&&v.config===release.config&&
      validChecks(v.checks)&&trace.test(v.trace??'')&&hex.test(v.proofSha256??'')&&v.presigns===0&&v.uploads===0&&
      v.journal==='EXACT_SELECTED_CONTAINER_MATCH','HOST_EVIDENCE_NOT_QUALIFIED');
    const observed=io.now();
    const cutoff=Math.min(Date.parse(s.rollbackApproval.expiresAt),release.rollbackCutoff,release.candidateCutoff);
    need(Number.isFinite(observed)&&observed>=started&&observed<cutoff,'IMMEDIATE_CHECKS_EXPIRED');
    const finish=budget.tail('FINALIZE',latestFinalize);
    finalAttempt=true;
    await fixed('finalize',release.candidate,finish.slot('FINALIZE_COMMAND',time.finalize,true));
    await fixed('verify',release.candidate,finish.slot('FINAL_VERIFY',time.terminalVerify,true));
    await io.target({...scope,stage:finish.slot('FINAL_ALB',time.terminalAlb,true)});
    const completed=io.now();
    need(completed>=observed&&completed<cutoff,'FINALIZATION_WINDOW_EXPIRED');
    const hostPass={schema:1,status:'PASS',repository:s.repository,workflowSha:s.sha,run:s.run,attempt:s.attempt,target:node,instance,
      source:s.candidate.sha,candidate:s.candidate.manifestDigest,previous:s.previousDigest,approvalId:approvalId(s.candidate),
      documentName:release.document.name,documentVersion:release.document.version,documentHash:s.documentHash,
      evidenceDocumentName:evidencePin.name,evidenceDocumentVersion:evidencePin.version,evidenceDocumentHash:evidencePin.hash,
      deploymentId:deployment,finalized:true,journal:v.journal,trace:v.trace,proofSha256:v.proofSha256,presigns:0,uploads:0,
      completedAt:new Date(completed).toISOString(),checks:v.checks};
    budget.seal();s.hostPass=hostPass;s.hostPassSha256=sealPass(hostPass);s.deploymentOutcome='SUCCEEDED';io.persist(s);budget.seal();
    return 'SUCCEEDED';
  } catch (error) {
    delete s.hostPass;delete s.hostPassSha256;
    // Every production fixed command already spent its bounded, same-ID reconciliation slot.
    // Never send restore while an unresolved fixed command could still hold the deployment lock.
    s.forwardStop=error?.phase??'FIXED_OR_EVIDENCE_CHECK_FAILED';
    try {
      if(finalAttempt)throw Error('FINALIZE_REQUIRES_RECONCILIATION');
      need(!saved.uncertain&&!saved.restoreIntent&&io.now()<Math.min(release.rollbackCutoff,Date.parse(s.rollbackApproval.expiresAt)),
        'ROLLBACK_NOT_SAFE');
      const recovery=budget.tail('RESTORE',latestRestore);
      const restore=recovery.slot('RESTORE_COMMAND',time.restore,true);
      saved.restoreIntent=true;io.persist(s);
      await fixed('restore',release.previous,restore);
      await fixed('verify',release.previous,recovery.slot('OLD_VERIFY',time.terminalVerify,true));
      await verifyRecovery(recovery);
      budget.seal();s.deploymentOutcome='BLOCKED_RECOVERED';io.persist(s);budget.seal();
      return s.deploymentOutcome;
    } catch (recoveryError) {
      s.recoveryStop=recoveryError?.phase??'TERMINAL_STATE_NOT_VERIFIED';
      s.deploymentOutcome='CRITICAL_RECONCILE_NO_REDISPATCH';
    }
    io.persist(s);
    return s.deploymentOutcome;
  }
}
