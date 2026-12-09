import 'zone.js';
import { Component, OnInit, OnDestroy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { bootstrapApplication } from '@angular/platform-browser';
interface Candle {start:string;open:number;high:number;low:number;close:number;volume:number}
interface Indicator {minutes:number;count:number;lastStart:string|null;close:number|null;ema20:number|null;ema50:number|null;rsi14:number|null;atr14:number|null;adx14:number|null;bbMid:number|null;bbUpper:number|null;bbLower:number|null;recent:Candle[]}
interface TechnicalView {index:string;asOf:string;spotSymbol:string;futureSymbol:string;sessionDate:string;lastCompletedEnd:string;fresh:boolean;spotMinutes:number;futureMinutes:number;openingRangeReady:boolean;openingHigh:number|null;openingLow:number|null;futureVwap:number|null;futureLastEnd:string|null;frames:Indicator[];notice:string}
interface LiveBars {notice:string;symbols:{symbol:string;lastTick:string;frames:{minutes:number;bars:(Omit<Candle,"volume"> & {observedMinutes:number})[]}[]}[]}
interface KiteStatus {configured:boolean;connected:boolean;mode:string;now:string}
interface KiteQuote {symbol:string;expiry:string|null;strike:number|null;right:string|null;lotSize:number|null;instrumentToken:number|null;lastPrice:number|null;bid:number|null;ask:number|null;bidQty:number|null;askQty:number|null;volume:number|null;oi:number|null;timestamp:string|null;lastTradeTime:string|null}
interface KiteSnapshot {index:string;expiry:string;expiries:string[];indexExpiryToday:boolean;receivedAt:string;marketHours:boolean;spot:KiteQuote;vix:KiteQuote;future:KiteQuote|null;options:KiteQuote[];notice:string}
interface StreamTick {ltp:number;volume:number|null;oi:number|null;bid:number|null;ask:number|null;bidQty:number|null;askQty:number|null;exchangeTime:string|null;receivedAt:string}
interface StreamQuote {token:number;symbol:string;index:string;expiry:string|null;right:string|null;strike:number|null;lotSize:number|null;tick:StreamTick|null;ageSeconds:number|null;fresh:boolean;depthReady:boolean}
interface StreamState {state:string;note:string|null;marketHours:boolean;now:string;lastFrame:string|null;frames:number;subscriptions:number;quotes:StreamQuote[]}
interface Leg {right:string;side:string;strike:number;bid:number;ask:number}
interface Entry {index:string;strategy:string;expiry:string;lotSize:number;margin:number;cost:number;checked:boolean;legs:Leg[]}
interface Position {id:string;entry:Entry;credit:number;maxLoss:number;maxProfit:number;stop:number;pnl:number;peak:number;floor:number;trailing:boolean;marked:string;quotes:Leg[]}
interface Pending {id:string;preview:Position;expires:string}
interface Closed {position:Position;closedAt:string;reason:string}
interface State {now:string;entryWindow:boolean;exitDue:boolean;active:Position|null;pending:Pending|null;closed:Closed[];events:unknown[]}
interface ScorePart {name:string;earned:number;possible:number;evidence:string;available:boolean}
interface Score {bias:string;directionScore?:number|null;confirmationDetail?:string;confirmationSummary?:string|null;entryCap?:number;score:number;parts:ScorePart[];confirmed:boolean;dataCompleteness:number}
interface ResearchLeg {symbol:string;right:string;side:string;strike:number;lotSize:number;bid:number;ask:number;model:{iv:number;delta:number;gamma:number;thetaDay:number;vegaPoint:number}}
interface Candidate {lots?:number;index:string;strategy:string;expiry:string;confidence:number;legs:ResearchLeg[];credit:number;maxLoss:number;maxProfit:number;cost:number;scenarioProfit:number;margin:number;stop:number}
interface ResearchPosition {id:string;opened:string;trade:Candidate;pnl:number;peak:number;floor:number;marked:string;marks:ResearchLeg[];worst:number}
interface ResearchState {engineVersion?:string;usedMarginToday?:number;dailyStop?:number;availableCapital?:number;now:string;armed:boolean;note:string;monitor:string;scanning:boolean;scanned:string|null;offer:{id:string;expires:string;candidate:Candidate}|null;analyses:{index:string;time:string;scores:Score[];note:string;candidates:Candidate[]}[];active:ResearchPosition|null;closed:{position:ResearchPosition;closedAt:string;reason:string}[];events:{time:string;type:string;detail:string}[];net:number}
@Component({selector:'app-root',standalone:true,imports:[CommonModule,FormsModule],templateUrl:'./app.html'})
class App implements OnInit,OnDestroy {
 tab="overview"; tabs=[{id:"overview",label:"Overview"},{id:"market",label:"Market data"},{id:"forward",label:"Signal accuracy"},{id:"analysis",label:"Technical analysis"},{id:"evidence",label:"Market evidence"},{id:"backtest",label:"Backtesting"},{id:"journal",label:"Trade journal"},{id:"archive",label:"Legacy journal"}];
 estimatedCostPerLot: number | null = null;
 get paperPerformance() {
   const cost = this.estimatedCostPerLot;
   if (cost === null || !Number.isFinite(cost) || cost < 0 || !this.research) return null;
   const trades = this.research.closed.filter(x => x.position.trade.index === this.forwardIndex);
   const pnl = trades.map(x => x.position.pnl + x.position.trade.cost - cost * (x.position.trade.lots || 1));
   return {count:pnl.length, wins:pnl.filter(value => value > 0).length, net:pnl.reduce((a,b) => a+b,0)};
 }
 forwardIndex = "NIFTY";
 forwardReport: {status:string; observations:number; pending:number; missing:number;
   metrics:{label:string;bias:string;called:number;correct:number;actual:number}[];
   recent:{issued:string;start:string;price:string;vwap:string;breadth:string;evidence:string;outcome:string|null}[]} | null = null;
 forwardError = "";
 async loadForward() {
   const index = this.forwardIndex;
   try {
     const response = await fetch('/api/research/forward?index=' + index, {cache:'no-store'});
     if (!response.ok) throw Error();
     const result = await response.json();
     if (index === this.forwardIndex) { this.forwardReport = result; this.forwardError = ""; }
   } catch { if (index === this.forwardIndex) this.forwardError = "Signal journal unavailable"; }
 }
 get currentTabLabel(): string { return this.tabs.find(item => item.id === this.tab)?.label ?? "Workspace"; }
 evidence:any[]=[]; oiEvidence:any[]=[]; evidenceError=""; evidenceTimer=0;
 async refreshEvidence(){try{const [a,b]=await Promise.all([fetch('/api/evidence/cues',{cache:'no-store'}),fetch('/api/evidence/oi',{cache:'no-store'})]);if(!a.ok||!b.ok)throw Error('Evidence API unavailable');this.evidence=await a.json();this.oiEvidence=await b.json();this.evidenceError='';}catch(e){this.evidenceError=e instanceof Error?e.message:'Evidence unavailable';}}

 backtestIndex="NIFTY"; backtestFrom="2024-12-01"; backtestTo="2026-11-30"; backtestMode="Directional"; backtestLot=65; backtestMargin=50000; backtestCosts=200; backtestSlippage=.5; backtestTenor=3;
 backtest:any=null; archiveState:any=null; sampleReport:any=null; backtestError=""; backtestBusy=false; archiveConfirmed=false; backtestTimer=0; backtestPolling=false;
 async refreshBacktest(){if(this.backtestPolling||this.backtestBusy)return;this.backtestPolling=true;try{const [a,b]=await Promise.all([fetch('/api/backtest/state',{cache:'no-store'}),fetch('/api/archive/state',{cache:'no-store'})]);if(!a.ok||!b.ok)throw Error('Backtest API unavailable');const next=await a.json();if(next.status==='Completed'){if(this.backtest?.status!=='Completed'||!this.backtest?.report){const full=await fetch('/api/backtest/report',{cache:'no-store'});if(!full.ok)throw Error('Replay report unavailable');this.backtest=await full.json();}else this.backtest={...next,report:this.backtest.report};}else this.backtest=next;this.archiveState=await b.json();}catch(e){this.backtestError=e instanceof Error?e.message:'Backtest API unavailable';}finally{this.backtestPolling=false;}}
 async backtestAction(path:string,body:unknown){if(this.backtestBusy)return;this.backtestBusy=true;this.backtestError='';try{const r=await fetch('/api/'+path,{method:'POST',headers:{'Content-Type':'application/json','X-AlgoTrader-Local':'1'},body:JSON.stringify(body)});const v=await r.json();if(!r.ok)throw Error(v.error||'Request rejected');if(path.startsWith('archive/'))this.archiveState=v;else this.backtest=v;}catch(e){this.backtestError=e instanceof Error?e.message:'Request failed';}finally{this.backtestBusy=false;}}
 startBacktest(){return this.backtestAction('backtest/start',{index:this.backtestIndex,from:this.backtestFrom,to:this.backtestTo,mode:this.backtestMode,lotSize:this.backtestLot,margin:this.backtestMargin,costs:this.backtestCosts,slippage:this.backtestSlippage,tenorDays:this.backtestTenor});}
 async loadPrevious(){try{const r=await fetch('/api/backtest/previous');const v=await r.json();if(!r.ok)throw Error(v.error||'No saved report');this.downloadReport(v,'previous-replay-report.json');}catch(e){this.backtestError=e instanceof Error?e.message:'Saved report unavailable';}}
 async loadSample(){try{const r=await fetch('/api/backtest/sample');if(!r.ok)throw Error('Sample unavailable');this.sampleReport=await r.json();}catch(e){this.backtestError=e instanceof Error?e.message:'Sample unavailable';}}
 saveBacktest(){if(this.backtest?.report)this.downloadReport(this.backtest.report,'historical-replay-report.json');}
 downloadReport(report:unknown,name:string){const u=URL.createObjectURL(new Blob([JSON.stringify(report,null,2)],{type:'application/json'}));const a=document.createElement('a');a.href=u;a.download=name;a.click();URL.revokeObjectURL(u);}
 get btAccuracy(){const a=this.backtest?.report?.signals as {correct:boolean}[]|undefined;return a?.length?100*a.filter(s=>s.correct).length/a.length:null;}
 get btWinRate(){const a=this.backtest?.report?.trades as {netPnl:number}[]|undefined;return a?.length?100*a.filter(s=>s.netPnl>0).length/a.length:null;}
 get btProfitFactor(){const a=this.backtest?.report?.trades as {netPnl:number}[]|undefined;if(!a?.length)return '—';const gain=a.reduce((s,x)=>s+Math.max(x.netPnl,0),0),loss=-a.reduce((s,x)=>s+Math.min(x.netPnl,0),0);return loss?(gain/loss).toFixed(2):gain>0?'∞':'—';}
 trackAnalysis(_index:number, item:ResearchState["analyses"][number]):string{return item.index;}
 trackScore(_index:number, item:Score):string{return item.bias;}
 trackScorePart(_index:number, item:ScorePart):string{return item.name;}
 research:ResearchState|null=null;researchError="";researchBusy=false;researchPolling=false;sessionConfirmed=false;researchTimer=0;
 async refreshResearch(){if(this.researchPolling||this.researchBusy)return;this.researchPolling=true;try{const r=await fetch("/api/research/state",{cache:"no-store"});if(!r.ok)throw Error("Research API unavailable");this.research=await r.json();}catch{this.researchError="Research API unavailable.";}finally{this.researchPolling=false;}}
 async researchAction(action:string,body:unknown={}){if(this.researchBusy)return;this.researchBusy=true;this.researchError="";try{const r=await fetch("/api/research/"+action,{method:"POST",headers:{"Content-Type":"application/json","X-AlgoTrader-Local":"1"},body:JSON.stringify(body)});const v=await r.json();if(!r.ok)throw Error(v.error||"Research action rejected");this.research=v;}catch(e){this.researchError=e instanceof Error?e.message:"Research request failed";}finally{this.researchBusy=false;}}
 kite:KiteStatus|null=null; kiteError=''; kiteLoginUrl=''; kiteBusy=false; requestToken=''; marketIndex='NIFTY'; marketExpiry=''; snapshot:KiteSnapshot|null=null;
 stream:StreamState|null=null;streamBusy=false;streamError='';streamPolling=false;streamIndex='NIFTY';streamTimer=0;
 technical:TechnicalView|null=null; technicalIndex='NIFTY'; technicalBusy=false; technicalError=''; liveBars:LiveBars|null=null; selectedMinutes=5;
 get frame(){return this.technical?.frames.find(f=>f.minutes===Number(this.selectedMinutes));}
 async loadTechnical(){if(this.technicalBusy)return;this.technicalBusy=true;this.technicalError='';this.technical=null;try{this.technical=await this.kiteCall<TechnicalView>('technical?index='+encodeURIComponent(this.technicalIndex));}catch(e){this.technicalError=e instanceof Error?e.message:'Historical data unavailable';}finally{this.technicalBusy=false;}}
 async loadLiveBars(){try{this.liveBars=await this.kiteCall<LiveBars>('live-bars');}catch{this.liveBars=null;}}
 get streamQuotes(){return this.stream?.quotes.filter(q=>q.index===this.streamIndex||q.symbol==='NSE:INDIA VIX')??[];}
 async refreshStream(){if(this.streamPolling||this.streamBusy)return;this.streamPolling=true;try{this.stream=await this.kiteCall<StreamState>('stream');this.streamError='';await this.loadLiveBars();}catch{this.stream=null;this.streamError='Stream status unavailable.';}finally{this.streamPolling=false;}}
 async streamAction(action:'start'|'stop'){if(this.streamBusy)return;this.streamBusy=true;this.streamError='';try{this.stream=await this.kiteCall<StreamState>('stream/'+action,{});}catch(e){this.streamError=e instanceof Error?e.message:'Stream request failed';}finally{this.streamBusy=false;}}
 async kiteCall<T>(path:string,body?:unknown):Promise<T>{const r=await fetch('/api/kite/'+path,{cache:'no-store',...(body===undefined?{}:{method:'POST',headers:{'Content-Type':'application/json','X-AlgoTrader-Local':'1'},body:JSON.stringify(body)})});const v=await r.json();if(!r.ok)throw Error(v.error||'Kite request failed');return v as T;}
 async kiteStatus(){try{this.kite=await this.kiteCall<KiteStatus>('status');}catch{this.kiteError='Start the .NET backend first.';}}
 async kiteAction(action:'login'|'connect'|'disconnect'|'snapshot'){if(this.kiteBusy)return;this.kiteBusy=true;this.kiteError='';try{if(action==='login'){const v=await this.kiteCall<{url:string}>('login');this.kiteLoginUrl=v.url;}else if(action==='connect'){const token=this.requestToken.trim();this.requestToken='';this.kite=await this.kiteCall<KiteStatus>('connect',{requestToken:token});this.snapshot=null;this.technical=null;}else if(action==='disconnect'){await this.streamAction('stop');this.kite=await this.kiteCall<KiteStatus>('disconnect',{});this.snapshot=null;this.technical=null;}else{this.snapshot=null;const q=new URLSearchParams({index:this.marketIndex});if(this.marketExpiry)q.set('expiry',this.marketExpiry);this.snapshot=await this.kiteCall<KiteSnapshot>('snapshot?'+q.toString());this.marketExpiry=this.snapshot.expiry;}}catch(e){this.kiteError=e instanceof Error?e.message:'Kite request failed';if(action!=='login')await this.kiteStatus();}finally{this.kiteBusy=false;}}
 resetMarket(){this.marketExpiry='';this.snapshot=null;}
 s:State|null=null; error=''; busy=false; reason=''; quotes:Leg[]=[]; activeId=''; timer=0;
 e:Entry={index:'NIFTY',strategy:'BearCall',expiry:'',lotSize:0,margin:0,cost:0,checked:false,legs:[]};
 ngOnInit(){void this.refreshEvidence();this.evidenceTimer=window.setInterval(()=>void this.refreshEvidence(),5000);void this.refreshBacktest();this.backtestTimer=window.setInterval(()=>void this.refreshBacktest(),2000);void this.refreshResearch();this.researchTimer=window.setInterval(()=>void this.refreshResearch(),1000);void this.kiteStatus();void this.refreshStream();this.streamTimer=window.setInterval(()=>void this.refreshStream(),1000);this.resetLegs(); void this.refresh(); this.timer=window.setInterval(()=>{if(!this.busy)void this.refresh()},2000)}
 ngOnDestroy(){window.clearInterval(this.evidenceTimer);window.clearInterval(this.backtestTimer);window.clearInterval(this.researchTimer);window.clearInterval(this.timer);window.clearInterval(this.streamTimer)}
 resetLegs(){const rights=this.e.strategy==='BullPut'?['PE']:this.e.strategy==='BearCall'?['CE']:['PE','CE'];this.e.legs=rights.flatMap(right=>['BUY','SELL'].map(side=>({right,side,strike:0,bid:0,ask:0})));}
 apply(v:State){this.s=v;if(v.active&&v.active.id!==this.activeId){this.activeId=v.active.id;this.quotes=v.active.quotes.map(l=>({...l}));}if(!v.active){this.activeId='';this.quotes=[];}}
 async refresh(){try{const r=await fetch('/api/state');if(!r.ok)throw Error('API unavailable');const v=await r.json();if(!this.busy)this.apply(v);}catch{if(!this.busy)this.error='API unavailable. Start the backend from VS Code.'}}
 async send(path:string,body:unknown){if(this.busy)return;this.busy=true;this.error='';try{const r=await fetch('/api/'+path,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});const v=await r.json();if(!r.ok)throw Error(v.error||'Request rejected');this.apply(v);}catch(e){this.error=e instanceof Error?e.message:String(e);}finally{this.busy=false;}}
 approve(){if(this.s?.pending)void this.send('approve',{id:this.s.pending.id,fresh:this.e});}
 mark(exit:boolean){if(this.s?.active)void this.send(exit?'exit':'mark',{positionId:this.s.active.id,legs:this.quotes});}
 download(){if(!this.s)return;const u=URL.createObjectURL(new Blob([JSON.stringify({closed:this.s.closed,active:this.s.active,events:this.s.events},null,2)],{type:'application/json'}));const a=document.createElement('a');a.href=u;a.download='paper-journal.json';a.click();URL.revokeObjectURL(u);}
 get net(){return this.s?.closed.reduce((a,c)=>a+c.position.pnl,0)??0;}
 get pendingValid(){return !!this.s?.pending&&Date.parse(this.s.pending.expires)>Date.now();}
 money(n:number){return new Intl.NumberFormat('en-IN',{style:'currency',currency:'INR',maximumFractionDigits:2}).format(n)}
}
bootstrapApplication(App).catch(console.error);
