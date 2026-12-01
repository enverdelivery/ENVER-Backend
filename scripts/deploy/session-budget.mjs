import {performance} from 'node:perf_hooks';
import {setTimeout as delay} from 'node:timers/promises';

const sec = n => n * 1000;
export const seconds = Object.freeze({session:3600, aws:2920, seal:2940, preflight:300,
  snapshot:105, deploy:730, candidateVerify:720, candidateChecks:225, challenge:10,
  hostEvidence:110, candidateAlb:100, baselineAlb:50, finalize:730, restore:730,
  terminalVerify:720, terminalAlb:150, recoveryReserve:1750, awsCall:15});
export const latestRestore = seconds.aws - seconds.recoveryReserve;
export const forwardEnd = latestRestore - 20; // Leave time to persist the decision and start the tail.
export const latestFinalize = Math.min(latestRestore,
  seconds.aws - seconds.finalize - seconds.terminalVerify - seconds.terminalAlb);
if (seconds.restore + seconds.terminalVerify + seconds.hostEvidence + seconds.terminalAlb >= seconds.recoveryReserve ||
    seconds.challenge + seconds.hostEvidence + seconds.candidateAlb >= seconds.candidateChecks ||
    forwardEnd >= latestFinalize || seconds.aws >= seconds.seal ||
    seconds.session - seconds.seal < 600) throw Error('INVALID_OIDC_BUDGET');

export class BudgetExceeded extends Error {
  constructor(phase) { super(`OIDC_BUDGET_${phase}`); this.phase = phase; }
}

// Anchor is written before the existing, sole AssumeRole; never reset it from an approval or AWS response.
export class SessionBudget {
  constructor(anchor, {wall=Date.now, mono=()=>performance.now(), sleep=delay}={}) {
    this.anchor=anchor; this.wall=wall; this.mono=mono; this.sleep=sleep;
    this.elapsedMs=wall()-anchor; this.lastMono=mono();
    if (!Number.isSafeInteger(anchor) || anchor <= 0 || !Number.isFinite(this.elapsedMs) || this.elapsedMs < 0)
      throw new BudgetExceeded('ANCHOR');
  }
  elapsed() {
    const m=this.mono();
    // Wall-clock rollback cannot give time back. A forward wall jump consumes budget immediately.
    this.elapsedMs=Math.max(this.elapsedMs+Math.max(0,m-this.lastMono),this.wall()-this.anchor);
    this.lastMono=m;
    return this.elapsedMs;
  }
  absolute(name, end) { return new Stage(this,name,sec(end)); }
  preflight() { return this.absolute('PREFLIGHT',seconds.preflight); }
  forward(name, duration) {
    return this.absolute('FORWARD',forwardEnd).slot(name,duration,true);
  }
  tail(name, startLimit) {
    this.absolute(name,startLimit).check();
    return this.absolute(name,seconds.aws);
  }
  seal() { this.absolute('SEAL',seconds.seal).check(); }
}

class Stage {
  constructor(budget,name,end) { this.budget=budget; this.name=name; this.end=end; }
  remaining() { return this.end-this.budget.elapsed(); }
  open() { return this.remaining()>0; }
  check() { if (!this.open()) throw new BudgetExceeded(this.name); }
  slot(name,duration,full=false) {
    const now=this.budget.elapsed(), end=now+sec(duration);
    if (now>=this.end || (full && end>this.end)) throw new BudgetExceeded(name);
    return new Stage(this.budget,name,Math.min(end,this.end));
  }
  timeout(max=sec(seconds.awsCall)) {
    const timeout=Math.floor(Math.min(max,this.remaining()-1000));
    if (timeout<1000) throw new BudgetExceeded(this.name);
    return timeout;
  }
  async pause(ms) {
    const remaining=this.remaining();
    if (remaining>0) await this.budget.sleep(Math.min(ms,remaining));
  }
}
