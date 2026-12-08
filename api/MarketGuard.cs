// Experimental entry-only quality filters. Independent of the existing 100-point score.
// No exchange constituent membership or official index weights are implied by this fixed sample.
record ParticipationQuote(string Symbol,double Price,double PreviousClose,DateTimeOffset At);
record ParticipationReport(int Expected,int CurrentCount,int Matched,int Up,int Down,int Flat,int Sectors,int UpSectors,int DownSectors,int DayUp,int DayDown,DateTimeOffset? At,string Note){
    public bool Ready=>Matched>=Math.Ceiling(Expected*.8)&&Sectors>=5;
    public double UpFraction=>Matched>0?(double)Up/Matched:0;
    public double DownFraction=>Matched>0?(double)Down/Matched:0;
    public string Detail=>$"Fixed large-cap NSE sample, not index constituent breadth: {Matched}/{Expected} matched; ~5m up {Up}, down {Down}, flat {Flat}; sectors {Sectors}, up {UpSectors}, down {DownSectors}; vs prior close up {DayUp}, down {DayDown} ({CurrentCount} quotes); {Note}";
}
sealed class ParticipationService(KiteReadOnly kite,KiteStream feed):BackgroundService{
    // Four liquid names per sector; equal votes, not market-cap contribution.
    internal static readonly Dictionary<string,string[]> Groups=new(){
        ["Banks"]=["HDFCBANK","ICICIBANK","SBIN","AXISBANK"],
        ["IT"]=["TCS","INFY","HCLTECH","WIPRO"],
        ["Auto"]=["MARUTI","M&M","BAJAJ-AUTO","EICHERMOT"],
        ["Consumer"]=["HINDUNILVR","ITC","NESTLEIND","TITAN"],
        ["Energy/utility"]=["RELIANCE","ONGC","NTPC","POWERGRID"],
        ["Industrial/material"]=["LT","ULTRACEMCO","TATASTEEL","JSWSTEEL"]
    };
    internal static readonly string[] Symbols=Groups.Values.SelectMany(x=>x).Select(x=>"NSE:"+x).ToArray();
    record Sample(DateTimeOffset At,Dictionary<string,ParticipationQuote> Quotes);
    readonly object gate=new(); readonly List<Sample> history=[];
    static ParticipationReport Missing(string note)=>new(Symbols.Length,0,0,0,0,0,0,0,0,0,0,null,note);
    public ParticipationReport Capture(DateTimeOffset now){lock(gate){
        var latest=history.LastOrDefault(x=>x.At<=now);
        if(latest==null||now-latest.At>TimeSpan.FromSeconds(90)||Technical.Ist(latest.At).Date!=Technical.Ist(now).Date)return Missing("Waiting for fresh sample");
        var baseline=history.LastOrDefault(x=>latest.At-x.At>=TimeSpan.FromMinutes(4.5)&&latest.At-x.At<=TimeSpan.FromMinutes(6.5)&&Technical.Ist(x.At).Date==Technical.Ist(latest.At).Date);
        return Measure(latest.Quotes,baseline?.Quotes,latest.At);
    }}
    internal static ParticipationReport Measure(Dictionary<string,ParticipationQuote> latest,Dictionary<string,ParticipationQuote>? prior,DateTimeOffset at){
        bool Fresh(ParticipationQuote q,DateTimeOffset t)=>q.Price>0&&q.PreviousClose>0&&(t-q.At).TotalSeconds is >=-2 and <=30;
        var fresh=latest.Where(x=>Symbols.Contains(x.Key)&&Fresh(x.Value,at)).ToDictionary(x=>x.Key,x=>x.Value);
        int Vote(double pct)=>pct>.03?1:pct<-.03?-1:0; // 3 bps deadband, no fabricated direction
        var day=fresh.Values.Select(x=>Vote(100*(x.Price/x.PreviousClose-1))).ToArray();
        Dictionary<string,int> votes=[];
        if(prior!=null)foreach(var x in fresh)if(prior.TryGetValue(x.Key,out var p)&&p.Price>0&&(at-p.At).TotalMinutes is >=4 and <=7&&Technical.Ist(p.At).Date==Technical.Ist(at).Date)votes[x.Key]=Vote(100*(x.Value.Price/p.Price-1));
        var sectorVotes=Groups.Values.Select(g=>g.Select(s=>"NSE:"+s).Where(votes.ContainsKey).Select(s=>votes[s]).ToArray()).Where(v=>v.Length>=3).Select(v=>v.Count(x=>x>0)>=3?1:v.Count(x=>x<0)>=3?-1:0).ToArray();
        return new(Symbols.Length,fresh.Count,votes.Count,votes.Values.Count(x=>x>0),votes.Values.Count(x=>x<0),votes.Values.Count(x=>x==0),sectorVotes.Length,sectorVotes.Count(x=>x>0),sectorVotes.Count(x=>x<0),day.Count(x=>x>0),day.Count(x=>x<0),at,prior==null?"Waiting for comparable 5-minute baseline":"Equal-weight cross-market proxy; no actual index weights");
    }
    protected override async Task ExecuteAsync(CancellationToken ct){using var timer=new PeriodicTimer(TimeSpan.FromSeconds(60));while(await timer.WaitForNextTickAsync(ct)){
        if(!feed.Capture().Ready)continue;
        try{using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(8));var q=await kite.ParticipationQuotes(Symbols,timeout.Token);var at=DateTimeOffset.UtcNow;lock(gate){history.RemoveAll(x=>at-x.At>TimeSpan.FromMinutes(12)||Technical.Ist(x.At).Date!=Technical.Ist(at).Date);history.Add(new(at,q));}}
        catch(Exception)when(!ct.IsCancellationRequested){/* No fabricated votes; stale previous sample will expire. */}
    }}
}
record MarketStructure(bool Ready,double RangeExpansion,double NetAtr,double Efficiency,double RelativeVolume,bool FailedUp,bool FailedDown,bool FollowUp,bool FollowDown,bool Expansion,string Note,double? TimeMatchedRvol=null);
record EntryFilterResult(double Ceiling,string Detail);
static class MarketGuard{
    // Compare the last four fully completed 5m bars against the same clock-time window
    // on at least five earlier sessions of the same futures contract. Median resists outliers.
    public static double? TimeMatchedVolume(Candle[] all,DateTimeOffset last){
        var windows=all.Where(x=>x.Start<=last&&x.Start.TimeOfDay>=last.TimeOfDay-TimeSpan.FromMinutes(15)&&x.Start.TimeOfDay<=last.TimeOfDay).GroupBy(x=>x.Start.Date);
        double? Volume(IEnumerable<Candle> group){var b=group.OrderBy(x=>x.Start).ToArray();return b.Length==4&&b[0].Start.TimeOfDay==last.TimeOfDay-TimeSpan.FromMinutes(15)&&b[^1].Start.TimeOfDay==last.TimeOfDay&&b.Zip(b.Skip(1),(a,z)=>z.Start-a.Start).All(t=>t==TimeSpan.FromMinutes(5))&&b.All(x=>x.Volume>0)?b.Sum(x=>(double)x.Volume):null;}
        var current=windows.FirstOrDefault(g=>g.Key==last.Date);if(current==null||Volume(current) is not {} v)return null;
        var history=windows.Where(g=>g.Key<last.Date).OrderByDescending(g=>g.Key).Select(g=>Volume(g)).OfType<double>().Take(10).Order().ToArray();
        if(history.Length<5)return null;double median=history.Length%2==1?history[history.Length/2]:(history[history.Length/2-1]+history[history.Length/2])/2;return median>0?v/median:null;
    }
    public static MarketStructure Structure(Candle[] futures,DateTimeOffset last,double atr,double? timeMatchedRvol=null){
        var bars=Technical.ContiguousSuffix(futures.Where(x=>x.Start.Date==last.Date&&x.Start<=last).OrderBy(x=>x.Start).ToArray(),5).TakeLast(9).ToArray();
        if(bars.Length<9||bars[^1].Start!=last||!double.IsFinite(atr)||atr<=0||bars.Any(x=>x.Volume<=0))return new(false,0,0,0,0,false,false,false,false,false,"Need nine contiguous completed same-session futures bars with volume");
        var baseline=bars.Take(5).ToArray();var recent=bars.Skip(5).ToArray();var tr=bars.Skip(1).Select((x,i)=>Math.Max(x.High-x.Low,Math.Max(Math.Abs(x.High-bars[i].Close),Math.Abs(x.Low-bars[i].Close)))).ToArray();
        double expansion=tr.Take(4).Average()>0?tr.Skip(4).Average()/tr.Take(4).Average():0;
        double net=(bars[^1].Close-baseline[^1].Close)/atr,path=bars.Skip(5).Select((x,i)=>Math.Abs(x.Close-bars[i+4].Close)).Sum();
        double efficiency=path>0?Math.Abs(net*atr)/path:0,rv=recent.Average(x=>(double)x.Volume)/baseline.Average(x=>(double)x.Volume);
        double high=baseline.Max(x=>x.High),low=baseline.Min(x=>x.Low),buffer=.12*atr;
        // A wick through the earlier range followed by a close back inside is a failed break, not confirmation.
        bool failUp=recent.TakeLast(2).Any(x=>x.High>high+buffer&&x.Close<high)&&bars[^1].Close<high;
        bool failDown=recent.TakeLast(2).Any(x=>x.Low<low-buffer&&x.Close>low)&&bars[^1].Close>low;
        bool followUp=recent.TakeLast(2).All(x=>x.Close>high+buffer),followDown=recent.TakeLast(2).All(x=>x.Close<low-buffer);
        bool expanding=efficiency>=.65&&(Math.Abs(net)>=1.2&&expansion>=1.35||Math.Abs(net)>=2.0);
        return new(true,expansion,net,efficiency,rv,failUp,failDown,followUp,followDown,expanding,$"4-bar move {net:+0.00;-0.00;0.00} ATR, efficiency {efficiency:F2}, true-range expansion {expansion:F2}x, RVOL {rv:F2}x vs preceding 5 bars (not time-of-day adjusted); prior range {low:F2}-{high:F2}; failed up/down {failUp}/{failDown}; sustained closes up/down {followUp}/{followDown}; same-clock RVOL {(timeMatchedRvol.HasValue?timeMatchedRvol.Value.ToString("F2",System.Globalization.CultureInfo.InvariantCulture)+"x":"unavailable")}",timeMatchedRvol);
    }
    public static EntryFilterResult Evaluate(string bias,MarketStructure s,ParticipationReport? p,OiReport? oi=null){
        double cap=100;List<string> why=[];void Limit(double value,string detail){cap=Math.Min(cap,value);why.Add(detail);}
        bool neutral=bias=="Neutral",bull=bias=="Bullish";double sign=bull?1:-1;
        if(!s.Ready)Limit(89,"structure/expansion not warmed up");
        if(s.TimeMatchedRvol==null)Limit(89,"same-clock relative-volume baseline unavailable");
        if(s.Ready&&neutral){if(s.Expansion)Limit(0,"directional volatility expansion: block neutral");}
        else if(s.Ready){
            if(bull?s.FailedUp:s.FailedDown)Limit(0,"failed breakout in proposed direction");
            if(s.Expansion&&sign*s.NetAtr<0)Limit(0,"directional expansion against setup");
            if(!(bull?s.FollowUp:s.FollowDown)&&sign*s.NetAtr>=.8&&(s.TimeMatchedRvol??s.RelativeVolume)<.85)Limit(79,"directional push without volume/follow-through");
        }
        if(p?.Ready!=true)Limit(89,"independent participation missing or incomplete");
        else if(neutral){
            bool up=p.UpFraction>=.70&&p.UpSectors>=4,down=p.DownFraction>=.70&&p.DownSectors>=4;
            if(s.Ready&&Math.Abs(s.NetAtr)>=.8&&(up&&s.NetAtr>0||down&&s.NetAtr<0))Limit(0,"broad directional participation aligned with futures move: block neutral");
            else if(up||down)Limit(79,"strong directional participation: neutral ceiling");
        }else{
            double supporting=bull?p.UpFraction:p.DownFraction,opposing=bull?p.DownFraction:p.UpFraction;int oppSectors=bull?p.DownSectors:p.UpSectors,goodSectors=bull?p.UpSectors:p.DownSectors;
            if(opposing>=.65&&oppSectors>=3)Limit(0,"broad sector opposition to proposed direction");
            else if(supporting<.55||goodSectors<3)Limit(79,"weak stock/sector participation: directional ceiling");
        }
        string oiDetail="Futures price/OI change unavailable";
        if(oi?.FuturesPriceChangePct is {} fp&&oi.FuturesOiChangePct is {} fo){string interpretation=Math.Abs(fp)<.03||Math.Abs(fo)<.20?"small/mixed change":fp>0?(fo>0?"long buildup heuristic":"short covering heuristic"):(fo>0?"short buildup heuristic":"long unwinding heuristic");oiDetail=$"Futures price {fp:+0.00;-0.00;0.00}%, OI {fo:+0.00;-0.00;0.00}%: {interpretation} (already scored; not a separate vote)";}
        return new(cap,$"Entry ceiling {cap:F0}; {(why.Count==0?"no contradiction detected":string.Join("; ",why))}. {s.Note}. {p?.Detail??"Participation unavailable"}. {oiDetail}");
    }
    // Instantaneous Black-76 shocks, same time-to-expiry, ±1 ATR and +2 absolute IV percentage points.
    // This is a model diagnostic and entry gate, not a loss bound or estimate of actual stop fills.
    public static decimal? StressLoss(ResearchCandidate c){
        if(c.StressAtr<=0||!double.IsFinite(c.StressAtr)||c.Legs.Length==0||c.Legs.Any(l=>!double.IsFinite(l.Model.Forward)||l.Model.Forward<=c.StressAtr||!double.IsFinite(l.Model.Years)||l.Model.Years<=0||!double.IsFinite(l.Model.Iv)||l.Model.Iv<=0))return null;
        decimal worst=0;
        foreach(double move in new[]{-c.StressAtr,0,c.StressAtr})foreach(double ivShift in new[]{0d,.02}){
            double debit=c.Legs.Sum(l=>{var m=l.Model;double price=Quant.Price(m.Forward+move,(double)l.Strike,m.Years,m.Iv+ivShift,l.Right=="CE"),half=(double)(l.Ask-l.Bid)/2;return l.Side=="SELL"?price+half:-Math.Max(0,price-half);});
            if(!double.IsFinite(debit)||Math.Abs(debit)>1e9)return null;
            worst=Math.Max(worst,((decimal)debit-c.Credit)*c.Quantity+c.Cost);
        }return worst;
    }
    public static string? Quality(ResearchCandidate c,decimal stress){
        if(c.Stop<=0||stress<0)return "Invalid stress or stop";
        if(stress>2*c.Stop)return $"Stress loss {stress:F2} exceeds 2x planned stop {c.Stop:F2} (±1 ATR, +2 IV points)";
        if(stress>0&&c.ScenarioProfit<.05m*stress)return $"Modeled favorable scenario {c.ScenarioProfit:F2} < 5% of adverse stress {stress:F2}; insufficient modeled reward relative to risk";
        return null;
    }
    public static void SelfTest(){
        void Check(bool x,string m){if(!x)throw new Exception("MarketGuard: "+m);}
        var now=new DateTimeOffset(2026,12,8,10,0,0,Technical.Offset);
        var before=ParticipationService.Symbols.ToDictionary(x=>x,x=>new ParticipationQuote(x,100,100,now.AddMinutes(-5)));
        var up=ParticipationService.Symbols.ToDictionary(x=>x,x=>new ParticipationQuote(x,101,100,now));
        var p=ParticipationService.Measure(up,before,now);Check(p.Ready&&p.Up==24&&p.UpSectors==6,"participation coverage");
        Check(!ParticipationService.Measure(up.Take(10).ToDictionary(x=>x.Key,x=>x.Value),before,now).Ready,"coverage not fabricated");
        Check(!ParticipationService.Measure(up,before,now.AddMinutes(1)).Ready,"stale quotes");
        var s=new MarketStructure(true,1.5,1.5,.8,1.5,false,false,true,false,true,"test",1.5);
        Check(Evaluate("Neutral",s,p).Ceiling==0&&Evaluate("Bearish",s,p).Ceiling==0&&Evaluate("Bullish",s,p).Ceiling==100,"expansion and breadth veto");
        Check(Evaluate("Bullish",s,null).Ceiling==89,"missing cap");Check(Evaluate("Bullish",s with{FailedUp=true},p).Ceiling==0,"failed breakout veto");
        Candle[] bars=Enumerable.Range(0,9).Select(i=>new Candle(now.AddMinutes(-40+5*i),100+i*3,102+i*3,99+i*3,101+i*3,100)).ToArray();
        var history=Enumerable.Range(1,6).SelectMany(d=>bars.TakeLast(4).Select(x=>x with{Start=x.Start.AddDays(-d),Volume=50})).Concat(bars).ToArray();
        Check(TimeMatchedVolume(history,now)==2&&TimeMatchedVolume(bars,now)==null,"time-matched RVOL, missing baseline");
        Check(Evaluate("Bullish",s with{TimeMatchedRvol=null},p).Ceiling==89,"missing RVOL cap");
        Check(Structure(bars,now,5).Expansion,"persistent direction");Check(!Structure(bars.Where((x,i)=>i!=3).ToArray(),now,5).Ready,"gap");Check(Structure(bars.Append(new(now.AddMinutes(5),100,200,90,190,10000)).ToArray(),now,5)==Structure(bars,now,5),"no future bar");
        var m=new OptionModel(100,0.01,.2,.2,.01,-1,.1);ResearchLeg[] legs=[new(1,"L","PE","BUY",80,1,1,1,m),new(2,"S","PE","SELL",95,1,3,3,m)];var c=new ResearchCandidate("NIFTY","BullPut",new DateOnly(2026,12,9),80,legs,2,13,2,0,1,100,1,1,5);
        Check(StressLoss(c).HasValue&&StressLoss(c with{StressAtr=0})==null,"stress available");Check(Quality(c,3)!=null&&Quality(c with{ScenarioProfit=.01m},1)!=null&&Quality(c,1)==null,"stress and reward gates");
        Console.WriteLine("Market guard self-tests passed.");
    }
}
