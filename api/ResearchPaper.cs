using System.Text.Json;
record ResearchOffer(Guid Id,DateTimeOffset Expires,ResearchCandidate Candidate);
record ResearchPosition(Guid Id,DateTimeOffset Opened,ResearchCandidate Trade,decimal Pnl,decimal Peak,decimal Floor,DateTimeOffset Marked,ResearchLeg[] Marks,decimal Worst=0);
record ResearchClose(ResearchPosition Position,DateTimeOffset ClosedAt,string Reason);
record ResearchEvent(DateTimeOffset Time,string Type,string Detail,object? Data=null);
class ResearchStore {public ResearchPosition? Active{get;set;} public List<ResearchClose> Closed{get;set;}=[]; public List<ResearchEvent> Events{get;set;}=[];}
record ResearchArm(bool Confirmed);
record ResearchApprove(Guid Id);
// All state and simulated positions local only. Never call a broker order API.
sealed class ResearchPaper(KiteStream feed,KiteReadOnly kite,TechnicalService tech,PaperJournal legacy,IWebHostEnvironment env,OpenInterestService oi,SentimentService sentiment,ParticipationService participation):BackgroundService
{
    readonly object gate=new(); readonly SemaphoreSlim approval=new(1,1); readonly string path=Path.Combine(env.ContentRootPath,"data","research-paper.json");
    ResearchStore? store; ResearchStore Journal=>store??=File.Exists(path)?JsonSerializer.Deserialize<ResearchStore>(File.ReadAllText(path))??throw new InvalidOperationException("Invalid research journal"):new();
    DateOnly? armed; ResearchOffer? offer; readonly Dictionary<string,TechnicalSnapshot> histories=new(); readonly Dictionary<string,ConfidenceHistory> confidenceHistories=new(); readonly Dictionary<string,DateTimeOffset> observedSignalBars=new(); SignalScore? previousActiveScore; DateTimeOffset lastSavedMark; Guid? confidencePosition; DateTimeOffset? lastConfidenceBar; int weakBars; bool confidenceExit; IndexAnalysis[] analyses=[]; string note="Arm a session only after checking holiday/event risk. Dynamic-lot experimental paper trading."; string monitor="No active position"; bool scanning; DateTimeOffset? scanned;
    ConfidenceHistory ConfidenceFor(string index){if(!confidenceHistories.TryGetValue(index,out var h))confidenceHistories[index]=h=new();return h;}
    static DateTimeOffset? ConfidenceBar(TechnicalSnapshot h)=>h.Frames.Single(f=>f.Minutes==5).LastStart;
    SignalScore[] PriorScores(string index,TechnicalSnapshot h)=>ConfidenceBar(h) is {} bar?ConfidenceFor(index).Prior(bar):[];
    static DateTimeOffset Now()=>Technical.Ist(DateTimeOffset.UtcNow);
    static DateOnly Day(DateTimeOffset n)=>DateOnly.FromDateTime(n.Date);
    static readonly TimeSpan EntryCutoff=new(15,0,0);
    static bool EntryWindow(DateTimeOffset n)=>Technical.InSession(n)&&n.TimeOfDay>=new TimeSpan(9,45,0)&&n.TimeOfDay<EntryCutoff;
    public bool HasPosition(){lock(gate)return Journal.Active!=null;}
    public WatchContract[] Pinned(){lock(gate){var p=Journal.Active;return p==null?[]:p.Trade.Legs.Select(l=>new WatchContract(l.Token,l.Symbol,p.Trade.Index,p.Trade.Expiry.ToString("yyyy-MM-dd"),l.Right,l.Strike,l.LotSize)).ToArray();}}
    void Save(){Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path+".tmp",JsonSerializer.Serialize(Journal,new JsonSerializerOptions{WriteIndented=true}));File.Move(path+".tmp",path,true);lastSavedMark=Now();}
    void Log(string type,string detail,object? data=null){Journal.Events.Add(new(Now(),type,detail,data));Save();}
    // Sequential positions only: daily deployed capital = largest actual basket margin used today.
    ResearchClose[] Today(DateTimeOffset n)=>Journal.Closed.Where(x=>x.ClosedAt.Date==n.Date).ToArray();
    decimal UsedMargin(DateTimeOffset n,decimal proposed=0)=>Math.Max(proposed,Math.Max(Today(n).Select(x=>x.Position.Trade.Margin).DefaultIfEmpty(0).Max(),Journal.Active?.Trade.Margin??0));
    decimal RealisedToday(DateTimeOffset n)=>Today(n).Sum(x=>x.Position.Pnl);
    public object Read(){lock(gate){var j=Journal;return new{mode="AUTOMATIC EXPERIMENTAL PAPER ONLY",engineVersion="7.3.23",now=Now(),armed=armed==Day(Now()),note,monitor,scanning,scanned,offer=offer?.Expires>Now()?offer:null,analyses,active=j.Active,closed=j.Closed.ToArray(),events=j.Events.TakeLast(100).ToArray(),net=j.Closed.Sum(x=>x.Position.Pnl),usedMarginToday=UsedMargin(Now()),dailyStop=-Quant.DailyFloor(UsedMargin(Now())),availableCapital=Quant.Capital-(j.Active?.Trade.Margin??0)};}}
    public object Export(){lock(gate)return new{active=Journal.Active,closed=Journal.Closed.ToArray(),events=Journal.Events.ToArray()};}
    public object Arm(bool confirmed){lock(gate){var n=Now();if(!confirmed||!Technical.InSession(n)||n.TimeOfDay>=EntryCutoff)throw new InvalidOperationException("Confirm normal trading session and no major event; arm before 15:00 IST.");if(legacy.HasActive())throw new InvalidOperationException("Close the existing legacy manual paper position first.");armed=Day(n);offer=null;note="Armed. Waiting for completed candles and fresh stream.";Log("Arm","User confirmed holiday/event calendar.");return Read();}}
    public object Disarm(){lock(gate){armed=null;offer=null;note="Disarmed. Existing paper position is still monitored.";Log("Disarm",note);return Read();}}
    string? RiskGate(ResearchCandidate? c,DateTimeOffset n){var j=Journal;if(armed!=Day(n)||!EntryWindow(n))return "Session not armed or entry window closed.";if(j.Active!=null||legacy.HasActive())return "An existing paper position must close first.";
        var today=j.Closed.Where(x=>x.Position.Opened.Date==n.Date||x.ClosedAt.Date==n.Date).ToArray();if(today.Length>=2)return "Daily trade count reached.";if(today.Length==1&&(today[0].Position.Pnl<=0||n-today[0].ClosedAt<TimeSpan.FromMinutes(15)||c!=null&&c.Confidence<=90))return "Re-entry requires first net profit, 15-minute cooldown and confidence >90.";
        if(j.Closed.TakeLast(3).Count()==3&&j.Closed.TakeLast(3).All(x=>x.Position.Pnl<0))return "Three consecutive losses; review required (no automatic reset).";
        var used=UsedMargin(n,c?.Margin??0);var realised=RealisedToday(n);
        if(UsedMargin(n)>0&&realised<=Quant.DailyFloor(UsedMargin(n)))return "Daily 1% deployed-margin loss stop reached.";
        if(c!=null&&!Quant.DeploymentAllowed(c.Margin,c.Confidence))return $"Actual basket margin {c.Margin:F2} invalid or above confidence ceiling {Quant.Capital*Quant.Allocation(c.Confidence):F2}.";
        if(c!=null&&(c.MaxLoss<=0||c.MaxLoss>Quant.Capital||c.Stop<=0||c.Stop>realised-Quant.DailyFloor(used)))return "Defined loss exceeds virtual capital, or daily stop budget insufficient.";return null;}
    static long DepthLots(ResearchLeg[] legs,FeedView f){if(!f.Ready||legs.Length==0)return 0;long result=long.MaxValue;foreach(var l in legs){var q=f.Quotes.FirstOrDefault(x=>x.Contract.Token==l.Token&&x.Contract.Symbol==l.Symbol&&x.Contract.LotSize==l.LotSize);if(q==null||!Quant.Depth(q))return 0;result=Math.Min(result,Math.Min(BookDepth.Quantity(q.Tick!.Bids),BookDepth.Quantity(q.Tick.Asks))/l.LotSize);}return result;}
    // Store quantity-weighted bid and ask for simulated entry/exit; margin endpoint gets worst actual price level (tick-aligned).
    static ResearchLeg[]? Requote(ResearchLeg[] legs,FeedView f,bool entry,int lots=1,bool worstForMargin=false){
        if(!f.Ready||lots<=0)return null;List<ResearchLeg> result=[];
        foreach(var l in legs){var q=f.Quotes.FirstOrDefault(x=>x.Contract.Token==l.Token&&x.Contract.Symbol==l.Symbol&&x.Contract.LotSize==l.LotSize);
            if(q==null||!q.Fresh||q.Tick?.Bid is not >0||q.Tick.Ask==null||q.Tick.Ask<q.Tick.Bid||(entry&&!Quant.Depth(q)))return null;
            long qty=(long)l.LotSize*lots;
            bool bidOk=BookDepth.TryFill(q.Tick.Bids,true,qty,out var bid,out var worstBid),askOk=BookDepth.TryFill(q.Tick.Asks,false,qty,out var ask,out var worstAsk);
            if(entry?(!bidOk||!askOk):(l.Side=="SELL"?!askOk:!bidOk))return null;
            result.Add(l with{Bid=bidOk?(worstForMargin?worstBid:bid):q.Tick.Bid.Value,Ask=askOk?(worstForMargin?worstAsk:ask):q.Tick.Ask.Value});
        }return result.ToArray();
    }
    static ResearchCandidate? Reprice(ResearchCandidate c,FeedView f,decimal margin,out string reason){
        reason="";
        if(!Quant.EntryExpiryAllowed(f.Expiring.Contains(c.Index),f.Day,c.Expiry)){reason="Expiry-day/expired contract";return null;}
        var l=Requote(c.Legs,f,true,c.Lots);if(l==null){reason="Fresh executable depth unavailable";return null;}
        decimal credit=l.Sum(x=>x.Side=="SELL"?x.Bid:-x.Ask),width=Math.Abs(l[0].Strike-l[1].Strike),max=(width-credit)*c.Quantity+c.Cost,profit=credit*c.Quantity-c.Cost;
        decimal stop=Quant.Risk(margin),scenario=c.ScenarioProfit+(credit-c.Credit)*c.Quantity,initialPnl=(credit-Quant.Debit(l))*c.Quantity-c.Cost;
        if(credit<=0||credit>=width||credit<c.Credit*.9m){reason=$"Invalid or deteriorated credit: {credit:F2}";return null;}
        // Reprice the actual defined loss; a change from the earlier quote is not itself a risk-limit breach.
        if(max<=0||max>Quant.Capital){reason=$"Repriced maximum loss {max:F2} outside permitted range (positive and at most virtual capital {Quant.Capital:F2}); previous estimate {c.MaxLoss:F2}";return null;}
        if(margin<=0||margin>Quant.Capital*Quant.Allocation(c.Confidence)){reason=$"Basket margin {margin:F2} invalid or exceeds allocation";return null;}
        if(profit<=0){reason=$"Maximum net profit {profit:F2} is not positive";return null;}
        if(!Quant.PositiveScenario(scenario)){reason=$"Net scenario profit {scenario:F2} is not positive (no percentage hurdle)";return null;}
        if(initialPnl<=-stop){reason=$"Initial mark {initialPnl:F2}, stop {stop:F2}: stop not feasible (bid/ask spread)";return null;}
        var result=c with{Legs=l,Credit=credit,MaxLoss=max,MaxProfit=profit,ScenarioProfit=scenario,Margin=margin,Stop=stop};
        var stress=MarketGuard.StressLoss(result);if(!stress.HasValue){reason="Adverse-move stress model unavailable";return null;}
        if(MarketGuard.Quality(result,stress.Value) is {} qualityReason){reason=qualityReason;return null;}
        return result with{StressLoss=stress};}
    internal static ResearchCandidate? SelectExecutable(IEnumerable<ResearchCandidate> sized, IEnumerable<ResearchCandidate> oneLots,
        FeedView snapshot, Func<ResearchCandidate,string?> riskGate, List<string> rejected)
    {
        static IEnumerable<ResearchCandidate> Rank(IEnumerable<ResearchCandidate> candidates) =>
            candidates.OrderByDescending(c => c.Margin >= Quant.DeploymentTarget).ThenByDescending(c => c.ScenarioProfit / c.Margin);

        foreach (var basket in Rank(sized).Concat(Rank(oneLots)))
        {
            var current = Reprice(basket, snapshot, basket.Margin, out var reason);
            if (current != null)
            {
                reason = riskGate(current) ?? "";
                if (reason.Length == 0) return current;
            }
            rejected.Add($"{basket.Index} {basket.Strategy}, {basket.Lots} lot(s): {reason}");
        }
        return null;
    }
    async Task<object> EnterAutomatically(Guid id,CancellationToken ct){await approval.WaitAsync(ct);try{ResearchOffer chosen;lock(gate){chosen=offer??throw new InvalidOperationException("No active offer.");if(chosen.Id!=id||chosen.Expires<=Now())throw new InvalidOperationException("Offer expired.");var reason=RiskGate(chosen.Candidate,Now());if(reason!=null)throw new InvalidOperationException(reason);}
        var c=chosen.Candidate;var fresh=Requote(c.Legs,feed.Capture(),true,c.Lots,true)??throw new InvalidOperationException("Quotes not executable. Wait for a fresh offer.");decimal margin=await kite.BasketMargin(fresh,ct,c.Lots);
        lock(gate){if(offer?.Id!=id||chosen.Expires<=Now())throw new InvalidOperationException("Offer expired during revalidation.");if(margin>c.Margin)throw new InvalidOperationException("Margin increased; wait for fresh offer.");var currentFeed=feed.Capture();if(!histories.TryGetValue(c.Index,out var h))throw new InvalidOperationException("Current indicator state unavailable.");var a=Quant.Analyse(c.Index,h,currentFeed,oi.Capture(c.Index,currentFeed),sentiment.Capture(currentFeed.Now),c,PriorScores(c.Index,h),participation.Capture(currentFeed.Now));
        // Validate the exact offered spread against the full current search, not its ranking.
        var newCandidate=a.Candidates.SingleOrDefault();
        if(newCandidate==null)throw new InvalidOperationException($"Offered spread no longer meets current bias/delta/hedge/scenario requirements. {a.Note}");
        // Keep the original offered credit as the deterioration reference, but refresh confidence,
        // model inputs and scenario at that credit. Reprice then adjusts once to the actual weighted fill.
        var currentCandidate=c with{Confidence=newCandidate.Confidence,Legs=newCandidate.Legs,StressAtr=newCandidate.StressAtr,ScenarioProfit=newCandidate.ScenarioProfit*c.Lots+(c.Credit-newCandidate.Credit)*c.Quantity};
        if(!Quant.DeploymentAllowed(margin,currentCandidate.Confidence))throw new InvalidOperationException($"Confidence {c.Confidence:F1} -> {currentCandidate.Confidence:F1}; margin {margin:F2} exceeds current permitted allocation {Quant.Capital*Quant.Allocation(currentCandidate.Confidence):F2} or is invalid.");
        var x=Reprice(currentCandidate,currentFeed,margin,out var repriceReason)??throw new InvalidOperationException(repriceReason);var n=Now();var reason=RiskGate(x,n);if(reason!=null)throw new InvalidOperationException(reason);var pnl=Quant.Pnl(x,x.Legs);Journal.Active=new(id,n,x,pnl,pnl,-x.Stop,n,x.Legs,Math.Min(0,pnl));offer=null;Log("EntryEvidence",$"Exact spread revalidated independently of rank; confidence {c.Confidence:F1} -> {x.Confidence:F1}; latest margin and risk gates passed; modeled stress loss {x.StressLoss:F2}",a);Log("PaperEntry","Automatic paper entry; simultaneous full-quantity five-level weighted simulated fills; brokerage/taxes/exchange fees excluded (Cost=0)",Journal.Active);return Read();}
    }finally{approval.Release();}}
    public object Reject(Guid id){lock(gate){if(offer?.Id!=id)throw new InvalidOperationException("Offer changed.");Log("Rejected","User rejected paper offer",offer);offer=null;return Read();}}
    public object CloseNow(){lock(gate){if(Journal.Active==null)throw new InvalidOperationException("No active paper trade.");if(!Mark(true))throw new InvalidOperationException("No fresh executable marks. Position remains open; do not invent exit prices.");return Read();}}
    bool Mark(bool manual=false){var p=Journal.Active;if(p==null){monitor="No active position";return false;}var n=Now();var due=n.Date!=p.Opened.Date||n.TimeOfDay>=new TimeSpan(15,10,0);var marks=Requote(p.Trade.Legs,feed.Capture(),false,p.Trade.Lots);if(marks==null){monitor=due?"EXIT OVERDUE — fresh depth unavailable; remains open":"Waiting for fresh fixed-strike depth; stops cannot be evaluated";return false;}
        var pnl=Quant.Pnl(p.Trade,marks);var peak=Math.Max(p.Peak,pnl);var floor=Math.Max(Quant.Trailing(peak,p.Floor,p.Trade.Margin),Quant.DailyFloor(UsedMargin(n))-RealisedToday(n));var updated=p with{Pnl=pnl,Peak=peak,Floor=floor,Marked=n,Marks=marks,Worst=Math.Min(p.Worst,pnl)};string? why=manual?"ManualExit":due?"TimeExit":RealisedToday(n)+pnl<=Quant.DailyFloor(UsedMargin(n))?"DailyStop":pnl<=floor?(peak>=p.Trade.Margin*.005m?"TrailingStop":"InitialStop"):confidenceExit&&confidencePosition==p.Id?"ConfidenceWeakening":null;
        if(why!=null){Journal.Closed.Add(new(updated,n,why));Journal.Active=null;monitor="Paper exit: "+why;Log("PaperExit",why,Journal.Closed[^1]);}
        else{Journal.Active=updated;monitor="Fresh quantity-weighted five-level marks (paper)";if(peak>p.Peak||floor>p.Floor||updated.Worst<p.Worst||(n-lastSavedMark).TotalSeconds>30)Save();}return true;}
    protected override async Task ExecuteAsync(CancellationToken ct){await Task.WhenAll(ScanLoop(ct),MonitorLoop(ct));}
    async Task MonitorLoop(CancellationToken ct){using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));while(await timer.WaitForNextTickAsync(ct)){try{lock(gate){if(Journal.Active!=null)Mark();if(offer?.Expires<=Now()){Log("Expired","Paper offer expired",offer);offer=null;}}}catch(Exception){lock(gate){armed=null;offer=null;monitor="Monitoring/storage error — entries disabled. Check journal and connection.";}}}}
    async Task ScanLoop(CancellationToken ct){using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));while(await timer.WaitForNextTickAsync(ct)){try{var now=Now();bool shouldScan;lock(gate){shouldScan=Technical.InSession(now)&&((Journal.Active!=null&&now.TimeOfDay<new TimeSpan(15,10,0))||(armed==Day(now)&&now.TimeOfDay<EntryCutoff&&!legacy.HasActive()&&offer==null))&&(scanned==null||now-scanned.Value>TimeSpan.FromSeconds(55));if(shouldScan){scanning=true;scanned=now;}}if(!shouldScan)continue;
        var list=new List<IndexAnalysis>();
        foreach(var index in new[]{"NIFTY","SENSEX"}){
            try{
                var h=await tech.Refresh(index,ct);var f=feed.Capture();var o=oi.Capture(index,f);var cues=sentiment.Capture(f.Now);
                lock(gate){histories[index]=h;var row=Quant.Analyse(index,h,f,o,cues,priorScores:PriorScores(index,h),participation:participation.Capture(f.Now));list.Add(row);
                    if(ConfidenceBar(h) is {} bar){ConfidenceFor(index).Observe(bar,row.Scores);
                        if(row.Scores.Length>0&&(!observedSignalBars.TryGetValue(index,out var oldBar)||bar>oldBar)){
                            observedSignalBars[index]=bar;
                            Log("SignalObservation",$"{index} completed bar {bar:HH:mm}: {string.Join(", ",row.Scores.Select(z=>$"{z.Bias} {z.Score:F1}/cap {z.EntryCap:F0}"))}; preliminary candidates {row.Candidates.Length}",new{Index=index,Bar=bar,ObservedAt=f.Now,Scores=row.Scores.Select(z=>new{z.Bias,z.Score,z.DirectionScore,z.ConfirmationDetail,z.EntryCap,z.Confirmed,z.DataCompleteness,Filter=z.Parts.LastOrDefault()?.Evidence}),row.Note,Candidates=row.Candidates.Select(z=>new{z.Strategy,z.Confidence,z.ScenarioProfit,z.StressLoss,z.MaxLoss,z.Expiry,Strikes=z.Legs.Select(l=>new{l.Side,l.Right,l.Strike})})});
                        }
                    }else ConfidenceFor(index).Reset();}
            }catch(Exception) when(!ct.IsCancellationRequested){lock(gate){ConfidenceFor(index).Reset();}list.Add(new(index,Now(),[],"Historical refresh or scoring failed; no signal.",[]));}
        }
        lock(gate){analyses=list.ToArray();if(Journal.Active is {} active){
            if(confidencePosition!=active.Id){confidencePosition=active.Id;lastConfidenceBar=null;weakBars=0;confidenceExit=false;previousActiveScore=null;}
            var row=list.FirstOrDefault(x=>x.Index==active.Trade.Index);
            if(row!=null&&row.Scores.Length>0&&histories.TryGetValue(row.Index,out var hh)&&ConfidenceBar(hh) is {} bar&&bar!=lastConfidenceBar){
                string bias=active.Trade.Strategy=="BearCall"?"Bearish":active.Trade.Strategy=="BullPut"?"Bullish":"Neutral";
                var score=row.Scores.Single(x=>x.Bias==bias);
                weakBars=score.Score<70?(lastConfidenceBar.HasValue&&bar-lastConfidenceBar.Value==TimeSpan.FromMinutes(5)?weakBars+1:1):0;
                lastConfidenceBar=bar;if(weakBars>=2)confidenceExit=true;
                var changes=score.Parts.Select(part=>{var old=previousActiveScore?.Parts.FirstOrDefault(x=>x.Name==part.Name);return new{part.Name,Previous=old?.Earned,Current=part.Earned,Delta=old==null?(double?)null:part.Earned-old.Earned,WasAvailable=old?.Available,part.Available,part.Possible,part.Evidence};}).ToArray();
                string changed=string.Join("; ",changes.Where(x=>x.Delta.HasValue&&(Math.Abs(x.Delta.Value)>=.1||x.WasAvailable!=x.Available)).OrderBy(x=>x.Delta).Select(x=>$"{x.Name} {x.Previous:F1}->{x.Current:F1}{(x.Available?"":" (missing)")}"));
                Log("ActiveConfidence",$"{bias}: {score.Score:F2}; weak completed bars: {weakBars}; coverage {score.DataCompleteness:F1}/100; confirmed {score.Confirmed}; changes: {(changed.Length==0?"none/first observation":changed)}",new{Bar=bar,ActiveBias=bias,WeakBars=weakBars,Previous=previousActiveScore?.Score,Current=score.Score,Changes=changes,Scores=row.Scores});
                previousActiveScore=score;
            }else if(row!=null&&row.Scores.Length==0){Log("ActiveConfidenceUnavailable",row.Note,new{active.Id,active.Trade.Index});}
            note="Monitoring active position; new entries blocked.";continue;}
            note=RiskGate(null,Now())??"Checking paper entry confidence, candidate margin, positive scenario (excluding fees) and stop feasibility.";Log("Scan",note,analyses);if(RiskGate(null,Now())!=null)continue;}
        List<ResearchCandidate> valid=[],oneLots=[];List<string> rejected=[];foreach(var a in list.SelectMany(x=>x.Candidates.Take(3)).OrderByDescending(x=>x.ScenarioProfit/x.MaxLoss)){string label=$"{a.Index} {a.Strategy} [{string.Join(", ",a.Legs.Where(l=>l.Side=="SELL").Select(l=>$"{l.Strike} {l.Right}"))}]";var fresh=Requote(a.Legs,feed.Capture(),true,1,true);if(fresh==null){rejected.Add(label+": fresh depth unavailable");continue;}try{var oneMargin=await kite.BasketMargin(fresh,ct);var one=Reprice(a,feed.Capture(),oneMargin,out var why);if(one==null){rejected.Add(label+": "+why);continue;}
            // Preserve the independently margined one-lot basket if larger sizing fails or market depth falls.
            lock(gate){
                if(RiskGate(one,Now()) is {} oneReason) rejected.Add(label+": one lot: "+oneReason);
                else oneLots.Add(one);
            }
            int lots=Quant.SizeLimit(Quant.Capital*Quant.Allocation(one.Confidence),oneMargin,one.MaxLoss,DepthLots(one.Legs,feed.Capture()));
            if(lots<=0){rejected.Add(label+": no lots fit margin, virtual-capital loss bound or five-level depth limits");continue;}
            ResearchCandidate? sized=null; // verify actual full basket; linear estimate is only an upper sizing guess
            // Broker margin is not assumed linear. Search a bounded number of full-size baskets.
            // Depth and payoff bound constrain the search, but only actual margin may authorize entry.
            decimal ceiling=Quant.Capital*Quant.Allocation(one.Confidence);
            int hardMax=(int)Math.Min(Math.Min(decimal.Floor(Quant.Capital/one.MaxLoss),int.MaxValue),Math.Max(0L,DepthLots(one.Legs,feed.Capture())));
            int lo=2,hi=hardMax;var tried=new HashSet<int>();
            for(int attempt=0;lo<=hi&&attempt<8;attempt++){
                lots=Math.Clamp(lots,lo,hi);if(!tried.Add(lots))break;
                var snapshot=feed.Capture();var sizedFresh=Requote(one.Legs,snapshot,true,lots,true);
                if(sizedFresh==null){why=$"Full-quantity executable depth unavailable for {lots} lots";hi=Math.Min(lots-1,(int)Math.Min(int.MaxValue,DepthLots(one.Legs,snapshot)));if(lo<=hi)lots=hi;continue;}
                var margin=await kite.BasketMargin(sizedFresh,ct,lots);
                if(margin<=0){why="Invalid actual basket margin";break;}
                if(margin>ceiling){why=$"{lots} lots require {margin:F2}, above tier ceiling {ceiling:F2}";hi=lots-1;}
                else{var scaled=Quant.Size(one,lots);var attemptCandidate=Reprice(scaled,feed.Capture(),margin,out why);
                    if(attemptCandidate!=null){lock(gate){why=RiskGate(attemptCandidate,Now())??"";}
                        if(why==""){if(sized==null||attemptCandidate.Margin>sized.Margin)sized=attemptCandidate;
                            // Keep the best executable basket, including below-target deployment. Try larger quantities within the tier.
                            lo=lots+1;
                        }else hi=lots-1;
                    }else hi=lots-1;
                }
                if(lo<=hi){var estimate=decimal.Floor(lots*ceiling/margin);lots=(int)Math.Clamp(estimate,(decimal)lo,(decimal)hi);if(tried.Contains(lots))lots=lo+(hi-lo)/2;}
            }
            if(sized!=null)valid.Add(sized);}catch(Exception) when(!ct.IsCancellationRequested){rejected.Add(label+": basket margin request or validation failed");}}
        Guid? autoId=null;lock(gate){var current=SelectExecutable(valid,oneLots,feed.Capture(),c=>RiskGate(c,Now()),rejected);if(current==null){note=rejected.Count>0?"No trade: "+rejected[^1]:"No trade: no preliminary candidates. "+string.Join(" | ",list.Select(z=>$"{z.Index}: {z.Note}"));Log("NoTrade",note,rejected.ToArray());}else{offer=new(Guid.NewGuid(),Now().AddSeconds(30),current);note="Automatic paper entry: revalidating fresh prices and margin.";autoId=offer.Id;Log("AutoCandidate",$"{note} Actual planned margin {current.Margin:F2}; deployment target {Quant.DeploymentTarget:F2} (not mandatory); {current.Lots} lots.",offer);}}
        if(autoId is {} id){try{await EnterAutomatically(id,ct);lock(gate)note="Automatically opened paper position.";}catch(Exception ex) when(!ct.IsCancellationRequested){lock(gate){if(offer?.Id==id)offer=null;note="Automatic entry rejected by final revalidation: "+(ex is InvalidOperationException?ex.Message:"request failed");Log("AutoRejected",note);}}}
    }catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}catch(Exception){lock(gate){note="Scan failed; no entry. Check data and journal.";offer=null;}}finally{lock(gate)scanning=false;}}}
}
