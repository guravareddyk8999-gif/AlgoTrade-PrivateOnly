// Paper-only local evidence model; scores are NOT probabilities. No live execution.
record ScorePart(string Name,double Earned,double Possible,string Evidence,bool Available=true);
record SignalScore(string Bias,double Score,ScorePart[] Parts,bool Confirmed,double EntryCap=100,double? DirectionScore=null,string ConfirmationDetail="",string? ConfirmationSummary=null,bool LocalRangeBalanced=false){public double DataCompleteness=>Parts.Where(p=>p.Available).Sum(p=>p.Possible);}
record OptionModel(double Forward,double Years,double Iv,double Delta,double Gamma,double ThetaDay,double VegaPoint);
record ResearchLeg(long Token,string Symbol,string Right,string Side,decimal Strike,int LotSize,decimal Bid,decimal Ask,OptionModel Model);
record ResearchCandidate(string Index,string Strategy,DateOnly Expiry,double Confidence,ResearchLeg[] Legs,decimal Credit,decimal MaxLoss,decimal MaxProfit,decimal Cost,decimal ScenarioProfit,decimal Margin=0,decimal Stop=0,int Lots=1,double StressAtr=0,decimal? StressLoss=null){public int Quantity=>checked(Legs[0].LotSize*Math.Max(1,Lots));}
record IndexAnalysis(string Index,DateTimeOffset Time,SignalScore[] Scores,string Note,ResearchCandidate[] Candidates);
// Observed evidence from distinct completed bars, never repeated scans as new bars.
sealed class ConfidenceHistory
{
    DateTimeOffset? currentBar; SignalScore[] current=[]; SignalScore[] prior=[];
    public SignalScore[] Prior(DateTimeOffset bar)=>currentBar==bar?prior:currentBar.HasValue&&bar-currentBar.Value==TimeSpan.FromMinutes(5)&&bar.Date==currentBar.Value.Date?current:[];
    public void Observe(DateTimeOffset bar,SignalScore[] scores){
        // An unavailable refresh supplies no new observation. Prior() enforces five-minute adjacency.
        if(scores.Length==0||currentBar.HasValue&&bar<currentBar.Value)return;if(currentBar!=bar){prior=Prior(bar);currentBar=bar;}current=scores;}
    public void Reset(){currentBar=null;current=[];prior=[];}
}
// Price-action zones and traded-volume proxy; not exchange aggressor-side order flow.
// Same-session, distinct completed 5m candles only. No future candles enter the calculation.
static class AuctionEvidence
{
    const double ZoneWeight=10, VolumeWeight=8;
    public static ScorePart[] Parts(Candle[] futures,DateTimeOffset last,double atr,string bias)
    {
        ScorePart Missing(string name,double weight,string why)=>new(name,0,weight,why,false);
        ScorePart Grade(string name,double weight,double fraction,string evidence)=>new(name,Math.Round(weight*Math.Clamp(fraction,0,1),2),weight,evidence);
        var bars=futures.Where(x=>x.Start.Date==last.Date&&x.Start<=last).OrderBy(x=>x.Start).ToArray();
        // Do not bridge a missing bucket or accept duplicate bars in the lookback.
        bars=Technical.ContiguousSuffix(bars,5).TakeLast(13).ToArray();
        if(bars.Length<6||bars[^1].Start!=last||!double.IsFinite(atr)||atr<=0)
            return [Missing("Demand/supply zones",ZoneWeight,"Need six consecutive completed same-session futures bars and ATR"),Missing("Volume pressure",VolumeWeight,"Need six consecutive completed same-session futures bars")];
        var prev=bars.SkipLast(1).ToArray();var price=bars[^1].Close;
        var demand=new List<double>();var supply=new List<double>();
        for(int i=1;i<prev.Length-1;i++){
            var pivot=prev[i];var after=prev[i+1];
            // A pivot must have a following completed rejection bar. Ignore zones already broken on a subsequent close.
            if(pivot.Low<prev[i-1].Low&&pivot.Low<=after.Low&&after.Close-pivot.Low>=.35*atr&&prev.Skip(i+1).All(x=>x.Close>=pivot.Low-.10*atr))demand.Add(pivot.Low);
            if(pivot.High>prev[i-1].High&&pivot.High>=after.High&&pivot.High-after.Close>=.35*atr&&prev.Skip(i+1).All(x=>x.Close<=pivot.High+.10*atr))supply.Add(pivot.High);
        }
        double? d=demand.Where(x=>x<=price).Select(x=>(double?)x).Max();
        double? u=supply.Where(x=>x>=price).Select(x=>(double?)x).Min();
        double? brokeUp=supply.Where(x=>prev[^1].Close<=x+.10*atr&&price>x+.10*atr).Select(x=>(double?)x).Max();
        double? brokeDown=demand.Where(x=>prev[^1].Close>=x-.10*atr&&price<x-.10*atr).Select(x=>(double?)x).Min();
        double downRoom=d.HasValue?(price-d.Value)/atr:0,upRoom=u.HasValue?(u.Value-price)/atr:0;
        bool neutral=bias=="Neutral",bull=bias=="Bullish";
        double zone;
        if(neutral)zone=d.HasValue&&u.HasValue?Math.Min(Quant.Ramp(downRoom,.15,.75),Quant.Ramp(upRoom,.15,.75)):0;
        else if(bull)zone=Math.Max(d.HasValue?Quant.Fade(downRoom,.75,3):0,brokeUp.HasValue?Quant.Ramp((price-brokeUp.Value)/atr,.10,.50):0)*(u.HasValue?Quant.Ramp(upRoom,.15,.75):1);
        else zone=Math.Max(u.HasValue?Quant.Fade(upRoom,.75,3):0,brokeDown.HasValue?Quant.Ramp((brokeDown.Value-price)/atr,.10,.50):0)*(d.HasValue?Quant.Ramp(downRoom,.15,.75):1);
        string Level(double? x)=>x.HasValue?x.Value.ToString("F2",System.Globalization.CultureInfo.InvariantCulture):"none";
        var z=Grade("Demand/supply zones",ZoneWeight,zone,$"Futures close {price:F2}; prior confirmed demand {Level(d)}; supply {Level(u)}; break above {Level(brokeUp)}; break below {Level(brokeDown)}; ATR {atr:F2}; {prev.Length} prior bars; no zone is not a data outage");
        var recent=bars.TakeLast(3).ToArray();var baseline=bars.SkipLast(3).TakeLast(3).ToArray();
        if(recent.Concat(baseline).Any(x=>x.Volume<=0))return [z,Missing("Volume pressure",VolumeWeight,"Nonpositive completed futures volume in six-bar lookback")];
        // Close-location value in [-1,1], weighted by actual traded futures volume. Proxy, not buy/sell volume.
        double Clv(Candle x)=>x.High>x.Low?Math.Clamp((2*x.Close-x.High-x.Low)/(x.High-x.Low),-1,1):0;
        double recentVolume=recent.Sum(x=>(double)x.Volume),baseVolume=baseline.Sum(x=>(double)x.Volume);
        double pressure=recent.Sum(x=>Clv(x)*x.Volume)/recentVolume,ratio=recentVolume/baseVolume;
        double grade=neutral?Quant.Fade(Math.Abs(pressure)*Math.Clamp(ratio,1,2),.12,.60):Quant.Ramp((bull?1:-1)*pressure,.10,.65)*(.5+.5*Quant.Ramp(ratio,.8,1.4));
        return [z,Grade("Volume pressure",VolumeWeight,grade,$"3-bar volume-weighted close pressure {pressure:+0.000;-0.000;0.000}; relative volume {ratio:F2}x vs preceding 3 bars; actual futures volume, not aggressor-side volume")];
    }
    public static void SelfTest(){
        void Check(bool x,string s){if(!x)throw new Exception("Auction evidence: "+s);}
        var t=new DateTimeOffset(2026,12,7,9,15,0,Technical.Offset);
        Candle Bar(int i,double low,double high,double close,long v=100)=>new(t.AddMinutes(5*i),(low+high)/2,high,low,close,v);
        Candle[] balanced=[Bar(0,100,110,105),Bar(1,95,108,100),Bar(2,100,115,110),Bar(3,102,120,110),Bar(4,102,114,108),Bar(5,103,113,108)];
        var n=Parts(balanced,t.AddMinutes(25),10,"Neutral");
        Check(n.Sum(x=>x.Possible)==18&&n.All(x=>x.Available)&&n[0].Earned==10,"confirmed bracket and weights");
        var up=(Candle[])balanced.Clone();up[3]=Bar(3,102,120,120,200);up[4]=Bar(4,102,119,119,200);up[5]=Bar(5,110,130,130,200);
        var b=Parts(up,t.AddMinutes(25),10,"Bullish");var bear=Parts(up,t.AddMinutes(25),10,"Bearish");var nn=Parts(up,t.AddMinutes(25),10,"Neutral");
        Check(b[1].Earned==8&&bear[1].Earned==0&&nn[1].Earned==0,"directional and neutral volume response");
        var dn=up.Select(x=>x with{Open=250-x.Open,High=250-x.Low,Low=250-x.High,Close=250-x.Close}).ToArray();
        Check(Parts(dn,t.AddMinutes(25),10,"Bearish")[1].Earned==8,"bearish pressure symmetry");
        Check(Parts(balanced.Where((x,i)=>i!=2).ToArray(),t.AddMinutes(25),10,"Neutral").All(x=>!x.Available&&x.Earned==0),"gap is missing data");
        var future=balanced.Append(Bar(6,100,150,150,5000)).ToArray();Check(Parts(future,t.AddMinutes(25),10,"Neutral").SequenceEqual(n),"no lookahead");
        var zero=(Candle[])balanced.Clone();zero[5]=zero[5] with{Volume=0};Check(!Parts(zero,t.AddMinutes(25),10,"Neutral")[1].Available,"zero-volume missing");
        Candle[] flat=Enumerable.Range(0,6).Select(i=>Bar(i,100,110,105)).ToArray();var f=Parts(flat,t.AddMinutes(25),10,"Neutral");Check(f[0].Available&&f[0].Earned==0&&f[1].Earned==8,"no zone distinct from missing data");
        Console.WriteLine("Auction evidence self-tests passed.");
    }
}
// Separate descriptive regime evidence from executable setup suitability. Experimental, not probabilities.
record ContinuationEvidence(bool Supported,bool EntryReady,bool Exhaustion,double ExtensionAtr,double StructureGrade,string Detail);
static class TrendEvidence
{
    public static ContinuationEvidence Evaluate(bool up,MarketStructure structure,Candle[] futures,DateTimeOffset last,double atr,double vwap,double livePrice,double volumeFraction,double adx,double multi){
        double sign=up?1:-1;
        var bars=Technical.ContiguousSuffix(futures.Where(x=>x.Start.Date==last.Date&&x.Start<=last).OrderBy(x=>x.Start).ToArray(),5).TakeLast(9).ToArray();
        if(!structure.Ready||bars.Length<9||bars[^1].Start!=last||atr<=0)return new(false,false,false,0,0,"Continuation: insufficient completed structure");
        var recent=bars.TakeLast(3).ToArray();var prior=bars.SkipLast(3).TakeLast(3).ToArray();
        bool swings=up?recent.Max(x=>x.High)>prior.Max(x=>x.High)&&recent.Min(x=>x.Low)>prior.Min(x=>x.Low):recent.Min(x=>x.Low)<prior.Min(x=>x.Low)&&recent.Max(x=>x.High)<prior.Max(x=>x.High);
        bool follow=up?structure.FollowUp:structure.FollowDown,failed=up?structure.FailedUp:structure.FailedDown;
        var bar=bars[^1];double clv=bar.High>bar.Low?(2*bar.Close-bar.High-bar.Low)/(bar.High-bar.Low):0;
        bool exhaustion=sign*(bar.Close-bar.Open)<-.35*atr||sign*clv<-.4||failed;
        double extension=Math.Max(0,Math.Max(sign*(bar.Close-vwap),sign*(livePrice-vwap))/atr);
        double rvol=structure.TimeMatchedRvol??structure.RelativeVolume;
        bool supported=follow&&swings&&!failed&&!exhaustion&&structure.Efficiency>=.65&&sign*structure.NetAtr>=.8&&rvol>=1.15&&volumeFraction>=.625&&adx>=25&&multi>=.75;
        // Do not chase an extended move merely because the trend is strong. Require a cooler price/impulse before the alternative entry path.
        bool ready=supported&&extension<=2.5&&sign*structure.NetAtr<=2.5;
        double grade=(follow?0.4:0)+(swings?0.3:0)+.3*Quant.Ramp(sign*structure.NetAtr,.3,1.5)*Quant.Ramp(structure.Efficiency,.35,.8);
        return new(supported,ready,exhaustion,extension,grade,$"Continuation supported {supported}; entry ready {ready}; higher/lower swing structure {swings}; failed break {failed}; exhaustion proxy {exhaustion}; VWAP extension {extension:F2} ATR (alternative entry <=2.5); signed 4-bar move {sign*structure.NetAtr:F2} ATR (alternative entry <=2.5); RVOL {rvol:F2}x; directional volume fraction {volumeFraction:F2}");
    }
    public static double DirectionStrength(double trend,double multi,double opening,double structure,double momentum,double volume)=>Math.Round(25*trend+20*multi+15*opening+15*structure+15*momentum+10*volume,2);
    public static double DirectionMomentum(double signedRsi,double adx)=>Math.Min(Quant.Ramp(signedRsi,50,65),Quant.Ramp(adx,18,30));
    public static void SelfTest(){
        void Check(bool ok,string detail){if(!ok)throw new Exception("TrendEvidence: "+detail);}
        var now=new DateTimeOffset(2026,12,8,10,0,0,Technical.Offset);
        Candle[] bars=Enumerable.Range(0,9).Select(i=>new Candle(now.AddMinutes(-40+5*i),100+2*i,103+2*i,99+2*i,102+2*i,100)).ToArray();
        var structure=new MarketStructure(true,1.5,1.6,.9,1.5,false,false,true,false,true,"test",1.5);
        var safe=Evaluate(true,structure,bars,now,10,100,118,1,60,1);
        Check(safe.Supported&&safe.EntryReady,"persistent trend, acceptable extension");
        var stretched=Evaluate(true,structure with{NetAtr=3.23},bars,now,10,80,118,1,60,1);
        Check(stretched.Supported&&!stretched.EntryReady,"strong trend not a chase entry");
        Check(!Evaluate(true,structure with{FailedUp=true},bars,now,10,100,118,1,60,1).Supported,"failed breakout");
        Check(!Evaluate(true,structure,bars,now,10,100,118,.1,60,1).Supported,"weak volume");
        var bearish=bars.Select(x=>x with{Open=250-x.Open,High=250-x.Low,Low=250-x.High,Close=250-x.Close}).ToArray();
        var mirrored=Evaluate(false,structure with{NetAtr=-1.6,FollowUp=false,FollowDown=true},bearish,now,10,150,132,1,60,1);
        Check(mirrored.Supported&&mirrored.EntryReady,"bearish symmetry");
        Check(DirectionMomentum(85.4,62.42)==1&&DirectionMomentum(45,62.42)==0&&DirectionStrength(1,1,1,1,1,1)==100,"direction grade bounds and overbought trend recognition");
        Check(Evaluate(true,structure,bars.Append(new(now.AddMinutes(5),100,200,0,50,100)).ToArray(),now,10,100,118,1,60,1)==safe,"no future candles");
        Check(!Quant.EntryExpiryAllowed(true,new DateOnly(2026,12,8),new DateOnly(2026,12,15))&&!Quant.EntryExpiryAllowed(false,new DateOnly(2026,12,8),new DateOnly(2026,12,8))&&Quant.EntryExpiryAllowed(false,new DateOnly(2026,12,8),new DateOnly(2026,12,15)),"expiry observation does not permit entry");
        Console.WriteLine("Trend evidence self-tests passed.");
    }
}
static class Quant
{
    static double Pdf(double x)=>Math.Exp(-x*x/2)/Math.Sqrt(2*Math.PI);
    public static double Cdf(double x){double a=Math.Abs(x),t=1/(1+.2316419*a);double p=1-Pdf(a)*t*(.319381530+t*(-.356563782+t*(1.781477937+t*(-1.821255978+t*1.330274429))));return x>=0?p:1-p;}
    // Undiscounted Black-76, using contemporaneous option-implied forward. Rate=0 approximation.
    public static double Price(double f,double k,double t,double vol,bool call){if(t<=0||vol<=0)return Math.Max(0,call?f-k:k-f);double z=vol*Math.Sqrt(t),d1=(Math.Log(f/k)+z*z/2)/z,d2=d1-z;return call?f*Cdf(d1)-k*Cdf(d2):k*Cdf(-d2)-f*Cdf(-d1);}
    public static OptionModel? Fit(double f,double k,double t,double premium,bool call){if(f<=0||k<=0||t<=0||premium<=0||premium<=Price(f,k,t,0,call)+.01||premium>=Price(f,k,t,2,call))return null;double lo=.005,hi=2;for(int i=0;i<45;i++){double mid=(lo+hi)/2;if(Price(f,k,t,mid,call)>premium)hi=mid;else lo=mid;}double v=(lo+hi)/2,z=v*Math.Sqrt(t),d1=(Math.Log(f/k)+z*z/2)/z;return new(f,t,v,Cdf(d1)-(call?0:1),Pdf(d1)/(f*z),-f*Pdf(d1)*v/(2*Math.Sqrt(t)*365),f*Pdf(d1)*Math.Sqrt(t)*.01);}
    public static double? Forward(FeedQuote[] quotes,double spot){var pairs=quotes.Where(Depth).GroupBy(q=>q.Contract.Strike).Select(g=>{var c=g.FirstOrDefault(x=>x.Contract.Right=="CE");var p=g.FirstOrDefault(x=>x.Contract.Right=="PE");return(c,p,k:g.Key);}).Where(x=>x.c!=null&&x.p!=null&&x.k.HasValue).OrderBy(x=>Math.Abs((double)x.k!.Value-spot)).Take(5).Select(x=>(double)x.k!.Value+Mid(x.c!)-Mid(x.p!)).Order().ToArray();if(pairs.Length<3||pairs[^1]-pairs[0]>spot*.002)return null;return pairs[pairs.Length/2];}
    public static bool Depth(FeedQuote q)=>q.Fresh&&q.Contract.LotSize is >0&&q.Tick?.Bid is >0&&q.Tick.Ask>=q.Tick.Bid&&BookDepth.Quantity(q.Tick.Bids)>=q.Contract.LotSize&&BookDepth.Quantity(q.Tick.Asks)>=q.Contract.LotSize&&(q.Tick.Ask-q.Tick.Bid)/((q.Tick.Ask+q.Tick.Bid)/2)<=.03m;
    static double Mid(FeedQuote q)=>(double)((q.Tick!.Bid!.Value+q.Tick.Ask!.Value)/2);
    static decimal Credit(ResearchLeg[] l)=>l.Sum(x=>x.Side=="SELL"?x.Bid:-x.Ask);
    public static decimal Debit(ResearchLeg[] l)=>l.Sum(x=>x.Side=="SELL"?x.Ask:-x.Bid);
    public static decimal Allocation(double score)=>score<70?0:score<75?.50m:score<80?.55m:score<85?.60m:score<90?.65m:score<95?.75m:.80m;
    // Experimental paper-only expansion. Higher tiers can consider closer strikes and retain safer alternatives.
    public static double MaxShortDelta(double score)=>score<80?.15:score<85?.20:score<90?.25:score<95?.35:.45;
    // Paper experiment: retain lower-delta alternatives at every eligible confidence tier.
    public static double MinShortDelta(double score)=>.10;
    public static bool SameSpread(ResearchCandidate a,ResearchCandidate b)=>a.Index==b.Index&&a.Strategy==b.Strategy&&a.Expiry==b.Expiry&&a.Legs.Select(l=>(l.Token,l.Symbol,l.Side,l.LotSize)).SequenceEqual(b.Legs.Select(l=>(l.Token,l.Symbol,l.Side,l.LotSize)));
    public static ResearchCandidate[] SelectCandidates(IEnumerable<ResearchCandidate> candidates,ResearchCandidate? revalidate=null)=>revalidate==null?candidates.OrderByDescending(x=>x.ScenarioProfit/x.MaxLoss).Take(3).ToArray():candidates.Where(x=>SameSpread(x,revalidate)).ToArray();
    public static bool PositiveScenario(decimal scenario)=>scenario>0; // no percentage-of-margin entry hurdle
    public const decimal Capital=2500000m, DeploymentTarget=1250000m;
    // New automated paper positions intentionally exclude brokerage, taxes and exchange fees.
    // Preserve Cost on persisted positions for historical accounting; bid/ask spread still applies.
    public const decimal PaperRoundTripCost=0m;
    public static bool DeploymentAllowed(decimal margin,double confidence)=>confidence>=70&&margin>0&&margin<=Capital*Allocation(confidence);
    public static decimal Risk(decimal margin)=>margin*.01m;
    // Paper only: no fixed INR 25k defined-loss cap. Retain hedged payoff and total-capital solvency bound. New paper trades are fee-free simulations.
    public static ResearchCandidate Size(ResearchCandidate one,int lots)=>one with{Lots=lots,MaxLoss=one.MaxLoss*lots,MaxProfit=one.MaxProfit*lots,Cost=one.Cost,ScenarioProfit=one.ScenarioProfit*lots,StressLoss=one.StressLoss*lots,Margin=0,Stop=0};
    public static int SizeLimit(decimal allocation,decimal oneMargin,decimal oneLoss,long depthLots)=>oneMargin<=0||oneLoss<=0||allocation<=0?0:(int)Math.Max(0,Math.Min(Math.Min(decimal.Floor(allocation/oneMargin),decimal.Floor(Capital/oneLoss)),Math.Min(depthLots,int.MaxValue)));
    public static decimal Pnl(ResearchCandidate c,ResearchLeg[] marks)=>(c.Credit-Debit(marks))*c.Quantity-c.Cost;
    public static decimal DailyFloor(decimal usedMargin)=>-Math.Max(0,usedMargin)*.01m;
    public static decimal Trailing(decimal peak,decimal old,decimal margin)=>peak<margin*.005m?old:Math.Max(old,peak-margin*(peak>=margin*.01m?.0015m:.002m));
    // Continuous bounded evidence, not statistical probabilities. Experimental thresholds in ATR units.
    public static double Ramp(double x,double zero,double full)=>Math.Clamp((x-zero)/(full-zero),0,1);
    public static double Fade(double x,double full,double zero)=>1-Ramp(x,full,zero);
    public static double Band(double x,double lowZero,double lowFull,double highFull,double highZero)=>Math.Min(Ramp(x,lowZero,lowFull),Fade(x,highFull,highZero));
    static ScorePart Grade(string name,double weight,double fraction,string evidence,bool available=true)=>new(name,available?Math.Round(weight*Math.Clamp(fraction,0,1),2):0,weight,evidence,available);
    private sealed record EntrySignal(SignalScore Signal, double Confidence, bool Directional);

    private static EntrySignal? EligibleBias(SignalScore[] scores)
    {
        if (scores.Length < 2) return null;
        var top = scores.MaxBy(x => x.Score)!;
        var rivals = scores.Where(x => x.Bias != top.Bias).ToArray();
        if (rivals.Length == 0) return null;

        if (top.Confirmed && top.EntryCap >= 70 && top.Score >= 70
            && top.Score - rivals.Max(x => x.Score) >= 20)
            return new(top, Math.Min(top.Score, top.EntryCap), false);

        // Strong local direction can compensate for a weaker composite score in paper trading.
        // Limit this route to the smallest existing allocation and short-delta tier.
        var direction = scores.MaxBy(x => x.DirectionScore);
        if (direction is null || direction.Bias is not ("Bullish" or "Bearish")
            || !direction.Confirmed || direction.EntryCap < 70 || direction.Score < 60
            || direction.DirectionScore is not >= 80)
            return null;

        var directionalRivals = scores.Where(x => x.Bias != direction.Bias).ToArray();
        if (directionalRivals.Length == 0 || directionalRivals.Any(x => !x.DirectionScore.HasValue)
            || direction.DirectionScore.Value - directionalRivals.Max(x => x.DirectionScore!.Value) < 10)
            return null;

        return new(direction, Math.Min(74, direction.EntryCap), true);
    }

    private static (double Confidence, bool Early) EntryConfidence(EntrySignal current, EntrySignal? prior)
    {
        var signal = current.Signal;
        if (prior != null)
        {
            if (prior.Signal.Bias != signal.Bias) return (0, false);
            double coverageCeiling = Math.Min(signal.DataCompleteness, prior.Signal.DataCompleteness) < 95 ? 89 : 100;
            return (Math.Min(Math.Min(current.Confidence, prior.Confidence), coverageCeiling), false);
        }

        // A confirmed standard setup already incorporates multiple completed candles.
        bool clearLocalRange = signal.Bias == "Neutral" && signal.LocalRangeBalanced
            && signal.EntryCap == 100 && signal.DirectionScore >= 75;
        if (!current.Directional && (signal.DirectionScore >= 90 || clearLocalRange) && signal.Score >= 75 && signal.EntryCap >= 89)
            return (74, true);

        return (0, false);
    }
    private static bool BalancedAtVwap(Candle[] recent, DateTimeOffset last, double vwap, double live, double atr)
    {
        if (atr <= 0 || recent.Length is not (3 or 6) || Math.Abs(live - vwap) > .65 * atr) return false;
        for (int i = 0; i < recent.Length; i++)
        {
            var bar = recent[i];
            if (bar.Start.Date != last.Date || bar.Start != last.AddMinutes(5 * (i + 1 - recent.Length))
                || bar.Volume <= 0 || Math.Abs(bar.Close - vwap) > .65 * atr) return false;
        }
        return Math.Abs(recent[^1].Close - recent[0].Close) <= .5 * atr;
    }

    private static bool BalancedAtLocalVwap(Candle[] bars, DateTimeOffset last, double sessionVwap, double live, double atr)
    {
        if (bars.Length != 3 || bars.Any(b => b.Volume <= 0) || Math.Abs(live - sessionVwap) > 2.5 * atr) return false;
        double high = bars.Max(b => b.High), low = bars.Min(b => b.Low);
        if (high - low > 1.5 * atr || live < low || live > high) return false;
        double localVwap = bars.Sum(b => (b.High + b.Low + b.Close) / 3 * b.Volume) / bars.Sum(b => (double)b.Volume);
        return BalancedAtVwap(bars, last, localVwap, live, atr);
    }

    public static bool EntryExpiryAllowed(bool indexExpiryToday,DateOnly day,DateOnly expiry)=>!indexExpiryToday&&expiry>day;
    public static IndexAnalysis Analyse(string index,TechnicalSnapshot h,FeedView feed,OiReport? oi=null,CueView[]? cues=null,ResearchCandidate? revalidate=null,SignalScore[]? priorScores=null,ParticipationReport? participation=null){
        var now=Technical.Ist(feed.Now);var day=DateOnly.FromDateTime(now.Date);var options=feed.Quotes.Where(q=>q.Contract.Index==index&&(q.Contract.Right is "CE" or "PE")&&DateOnly.TryParse(q.Contract.Expiry,out var ex)&&ex>day).ToArray();var nearest=options.Select(q=>q.Contract.Expiry).Order().FirstOrDefault();options=options.Where(q=>q.Contract.Expiry==nearest).ToArray();
        IndexAnalysis Fail(string text)=>new(index,now,[],text,[]);
        if(!feed.Ready)return Fail("Stream not ready; scores unavailable.");
        bool expiryToday=feed.Expiring.Contains(index);
        if(!h.OpeningRangeReady||h.LastCompletedEnd.Date!=now.Date||(now-h.LastCompletedEnd).TotalSeconds is <0 or >120)return Fail("Missing current completed candles/opening range.");
        var a=h.Frames.Single(f=>f.Minutes==5);var b=h.Frames.Single(f=>f.Minutes==15);var c=h.Frames.Single(f=>f.Minutes==30);
        if(a.LastStart is not {} last||last.Date!=now.Date||(now-last.AddMinutes(5)).TotalMinutes is <0 or >6||a.Recent.Length<5||a.Close==null||a.Ema20==null||a.Ema50==null||a.Rsi14==null||a.Adx14==null||a.Atr14 is null or <=0||a.BbMid==null||a.BbUpper==null||a.BbLower==null||b.Ema20==null||c.Ema20==null||h.FutureVwap==null||h.FutureLastEnd is not {} fe||(now-fe).TotalSeconds is <0 or >120)return Fail("Insufficient contiguous candle or futures warm-up.");
        var spot=feed.Quotes.FirstOrDefault(q=>q.Contract.Symbol==h.SpotSymbol&&q.Fresh)?.Tick?.Ltp;var fut=feed.Quotes.FirstOrDefault(q=>q.Contract.Symbol==h.FutureSymbol&&q.Fresh)?.Tick?.Ltp;var vix=feed.Quotes.FirstOrDefault(q=>q.Contract.Symbol=="NSE:INDIA VIX"&&q.Fresh)?.Tick?.Ltp;
        if(spot is null or <=0||fut is null or <=0||vix is null or <=0)return Fail("Fresh spot, futures and VIX quotes required.");
        if(options.Length==0||!DateOnly.TryParse(options[0].Contract.Expiry,out var expiry)||expiry<=day||options.Any(q=>q.Contract.Expiry!=options[0].Contract.Expiry))return Fail("Option expiry unavailable/inconsistent.");
        double s=(double)spot.Value,fp=(double)fut.Value,atr=a.Atr14.Value;var fwd=Forward(options,s);if(fwd==null)return Fail("Insufficient synchronized liquid call/put pairs for forward/IV.");
        double years=(new DateTimeOffset(expiry.ToDateTime(new TimeOnly(15,30)),Technical.Offset)-now).TotalDays/365;
        var legs=options.Where(Depth).Select(q=>{var k=q.Contract.Strike!.Value;var m=Fit(fwd.Value,(double)k,years,Mid(q),q.Contract.Right=="CE");return m==null?null:new ResearchLeg(q.Contract.Token,q.Contract.Symbol,q.Contract.Right!,"SELL",k,q.Contract.LotSize!.Value,q.Tick!.Bid!.Value,q.Tick.Ask!.Value,m);}).OfType<ResearchLeg>().ToArray();
        if(legs.Length<6)return Fail("Too few valid liquid IV estimates.");
        var current=a.Recent.TakeLast(2).ToArray();var previous=a.Recent[^2];var prevEma=Technical.Ema(a.Recent.Take(a.Recent.Length-1).Select(x=>x.Close).ToArray(),20); // local slope proxy
        bool twoUp=current.All(x=>x.Start.Date==now.Date&&x.Start.TimeOfDay>=new TimeSpan(9,45,0)&&x.Close>h.OpeningHigh),twoDn=current.All(x=>x.Start.Date==now.Date&&x.Start.TimeOfDay>=new TimeSpan(9,45,0)&&x.Close<h.OpeningLow);
        var fs=h.FutureFive.Where(x=>x.Start.Date==now.Date).ToArray();
        var near=legs.OrderBy(x=>Math.Abs((double)x.Strike-fwd.Value)).Take(6).ToArray();double iv=near.Average(l=>l.Model.Iv);bool volOk=vix<=25&&iv is >=.06 and <=.35;
        // Use the matching completed futures bar for scoring; keep fresh live prices for confirmation and execution.
        if(fs.Length<6||fs[^1].Start!=last)return Fail("Matching completed futures bars unavailable for scoring.");
        double completedFuture=fs[^1].Close,vwap=h.FutureVwap.Value,adx=a.Adx14.Value,rsi=a.Rsi14.Value;
        double volGrade=Math.Min(Fade((double)vix.Value,23,30),Band(iv,.035,.06,.30,.45));
        var structure=MarketGuard.Structure(fs,last,atr,h.TimeMatchedRvol);
        SignalScore Direction(bool up){
            bool Above(double? x,double? y)=>x.HasValue&&y.HasValue&&(up?x>y:x<y);
            double sign=up?1:-1;
            bool trend=Above(a.Close,a.Ema20)&&Above(a.Ema20,a.Ema50)&&Above(fp,h.FutureVwap)&&Above(a.Ema20,prevEma);
            bool confirm=up?twoUp:twoDn;
            bool ordinaryMomentum=(up?a.Rsi14 is >55 and <75:a.Rsi14 is >25 and <45)&&a.Adx14>=25;
            double closeGrade(double? x,double? y,double scale)=>x.HasValue&&y.HasValue?Ramp(sign*(x.Value-y.Value)/atr,0,scale):0;
            double trendGrade=(closeGrade(a.Close,a.Ema20,.25)+closeGrade(a.Ema20,a.Ema50,.25)+closeGrade(completedFuture,vwap,.35)+closeGrade(a.Ema20,prevEma,.08))/4;
            double multi=new[]{a,b,c}.Average(x=>closeGrade(x.Close,x.Ema20,.35));
            double edge=up?h.OpeningHigh!.Value:h.OpeningLow!.Value;
            double breakout=current.Min(x=>sign*(x.Close-edge)/atr);
            double momentumGrade=Math.Min(up?Band(rsi,50,58,70,80):Band(rsi,20,30,42,50),Ramp(adx,18,30));
            string bias=up?"Bullish":"Bearish";
            var auction=AuctionEvidence.Parts(fs,last,atr,bias);
            double volumeFraction=auction[1].Earned/8;
            var continuation=TrendEvidence.Evaluate(up,structure,fs,last,atr,vwap,fp,volumeFraction,adx,multi);
            double regimeMomentum=TrendEvidence.DirectionMomentum(up?rsi:100-rsi,adx);
            bool momentum=ordinaryMomentum||(continuation.EntryReady&&(up?rsi>55:rsi<45));
            if(continuation.EntryReady){
                // At most 6/8 momentum and 6/10 zone credit for the alternative path. No double-counting as new weighted indicators.
                momentumGrade=Math.Max(momentumGrade,.75*regimeMomentum);
                if(auction[0].Available)auction[0]=auction[0] with{Earned=Math.Max(auction[0].Earned,6),Evidence=auction[0].Evidence+"; supported trend continuation (up to 6 points); "+continuation.Detail};
            }
            bool chase=continuation.Supported&&!continuation.EntryReady;
            bool localConfirmed=(confirm||continuation.EntryReady)&&trend&&momentum&&volOk&&!chase&&!continuation.Exhaustion;
            string? signalSummary = localConfirmed ? $"{bias} setup confirmed by " +
                (confirm ? "spot opening-range breakout." : "futures trend continuation.") : null;
            string checks=$"Opening breakout {confirm}; trend alignment {trend}; momentum {momentum} (ordinary {ordinaryMomentum}, continuation {continuation.EntryReady}); volatility {volOk}; extended alternative setup {chase}; {continuation.Detail}";
            double direction=TrendEvidence.DirectionStrength(trendGrade,multi,confirm?Ramp(breakout,0,.25):0,continuation.StructureGrade,regimeMomentum,volumeFraction);
            var p=new ScorePart[]{Grade("Trend",15,trendGrade,$"EMA20 {a.Ema20:F2}; EMA50 {a.Ema50:F2}; prior EMA20 {prevEma:F2}; futures close {completedFuture:F2}; VWAP {vwap:F2}",prevEma.HasValue),Grade("Timeframes",12,multi,$"5/15/30m close-vs-EMA20 normalized by 5m ATR {atr:F2}"),Grade("Opening range",12,confirm?Ramp(breakout,0,.25):0,$"Two closes; signed breakout {breakout:F2} ATR"),Grade("Momentum",8,momentumGrade,$"RSI {rsi:F2}; ADX {adx:F2}; {continuation.Detail}"),Grade("Volatility",10,volGrade,$"VIX {vix:F2}; local IV {iv:P2}")};
            p=p.Concat(auction).Concat(OpenInterestService.Parts(oi,bias,spot.Value)).Concat(cues==null?new[]{new ScorePart("Global cues",0,5,"Missing",false),new ScorePart("Institutional flow",0,5,"Missing",false)}:SentimentService.Parts(cues,false,bias).Concat(SentimentService.Parts(cues,true,bias))).ToArray();return new(bias,p.Sum(x=>x.Earned),p,localConfirmed,DirectionScore:direction,ConfirmationDetail:checks,ConfirmationSummary:signalSummary);
        }
        bool inside=current.All(x=>x.Start.Date==now.Date&&x.Close>h.OpeningLow&&x.Close<h.OpeningHigh);
        var recentFutures=fs.TakeLast(6).ToArray();bool crosses=recentFutures.Any(x=>x.Close>vwap)&&recentFutures.Any(x=>x.Close<vwap);
        bool around=Math.Abs(fp-vwap)<atr&&crosses;
        bool stable=a.Recent.TakeLast(5).All(x=>x.Close>=a.BbLower&&x.Close<=a.BbUpper)&&a.BbUpper-a.BbLower<=atr*8;
        double vwapDistance=Math.Abs(completedFuture-vwap)/atr;
        double crossGap=Math.Max(0,Math.Max(recentFutures.Min(x=>x.Close-vwap),recentFutures.Min(x=>vwap-x.Close)))/atr;
        double rangeOutside=Math.Max(0,current.Max(x=>Math.Max(h.OpeningLow!.Value-x.Close,x.Close-h.OpeningHigh!.Value)))/atr;
        double bandOutside=Math.Max(0,a.Recent.TakeLast(5).Max(x=>Math.Max(a.BbLower!.Value-x.Close,x.Close-a.BbUpper!.Value)))/atr;
        double bandWidth=(a.BbUpper!.Value-a.BbLower!.Value)/atr;
        double moveSize=Math.Abs(current[^1].Close-previous.Close)/atr;
        var np=new ScorePart[]{Grade("ADX",12,Fade(adx,18,28),$"ADX {adx:F2}; full <=18, zero >=28"),Grade("VWAP",12,Math.Min(Fade(vwapDistance,.65,1.75),Fade(crossGap,0,.75)),$"Completed futures close {completedFuture:F2}; live {fp:F2}; VWAP {vwap:F2}; distance {vwapDistance:F2} ATR; cross gap {crossGap:F2} ATR"),Grade("Opening range",10,Fade(rangeOutside,0,.75),$"Range {h.OpeningLow:F2}-{h.OpeningHigh:F2}; outside {rangeOutside:F2} ATR"),Grade("RSI",8,Band(rsi,32,43,57,68),$"RSI {rsi:F2}"),Grade("Bands",8,Math.Min(Fade(bandOutside,0,.75),Fade(bandWidth,7,10)),$"Outside {bandOutside:F2} ATR; width {bandWidth:F2} ATR"),Grade("Volatility",14,volGrade,$"VIX {vix:F2}; local IV {iv:P2}"),Grade("Momentum",3,Fade(moveSize,.65,1.75),$"Completed change {moveSize:F2} ATR")};
        np=np.Concat(AuctionEvidence.Parts(fs,last,atr,"Neutral")).Concat(OpenInterestService.Parts(oi,"Neutral",spot.Value)).Concat(cues==null?new[]{new ScorePart("Global cues",0,5,"Missing",false)}:SentimentService.Parts(cues,false,"Neutral")).ToArray();
        // Neutral direction/regime score: fixed 71-point local range evidence subset, rescaled to 100. No normalization by available data.
        string[] neutralRegimeNames=["ADX","VWAP","Opening range","RSI","Bands","Momentum","Demand/supply zones","Volume pressure"];
        double neutralDirection=Math.Round(100*np.Where(x=>neutralRegimeNames.Contains(x.Name)).Sum(x=>x.Earned)/71,2);
        SignalScore Guard(SignalScore x){var g=MarketGuard.Evaluate(x.Bias,structure,participation,oi);bool allowed=EntryExpiryAllowed(expiryToday,day,expiry);return x with{EntryCap=allowed?g.Ceiling:0,Parts=x.Parts.Append(new ScorePart("Independent entry filter (unweighted)",0,0,(allowed?"":"Expiry-day observation only; entry ceiling 0. Non-expiry guard: ")+g.Detail)).ToArray()};}
        var lastThree = recentFutures[^3..];
        bool threeBarBalance = BalancedAtVwap(lastThree, last, vwap, fp, atr);
        bool sixBarBalance = BalancedAtVwap(recentFutures, last, vwap, fp, atr);
        bool localBalance = BalancedAtLocalVwap(lastThree, last, vwap, fp, atr);
        bool vwapConfirmed = around || threeBarBalance || sixBarBalance || localBalance;
        var missing = new List<string>();
        if (!inside) missing.Add("two closes inside the opening range");
        if (!vwapConfirmed) missing.Add("a session VWAP cross or balance near session or three-bar VWAP");
        if (!stable) missing.Add("stable Bollinger bands");
        if (!(adx < 20)) missing.Add("ADX below 20");
        if (!volOk) missing.Add("VIX and option IV within limits");
        string neutralSummary = missing.Count > 0 ? "Waiting for " + string.Join(", ", missing) + "."
            : around ? "Range confirmed by a session VWAP cross."
            : threeBarBalance ? "Range confirmed by three closes near session VWAP."
            : sixBarBalance ? "Range confirmed by six closes near session VWAP."
            : "Range confirmed around the last 15 minutes’ volume-weighted price.";
        var neutral = new SignalScore("Neutral", np.Sum(x => x.Earned), np, missing.Count == 0,
            DirectionScore: neutralDirection, ConfirmationSummary: neutralSummary, LocalRangeBalanced: localBalance,
            ConfirmationDetail: $"Inside opening range {inside}; VWAP crossing/distance {around}; three/six-bar session VWAP balance {threeBarBalance}/{sixBarBalance}; three-bar local VWAP balance {localBalance}; bands stable {stable}; ADX <20 {adx<20}; volatility {volOk}");
        SignalScore[] scores=[Guard(Direction(true)),Guard(Direction(false)),Guard(neutral)];
        if(!EntryExpiryAllowed(expiryToday,day,expiry))return new(index,now,scores,"Expiry-day observation only; no executable candidates. Scores use next available expiry IV/OI. "+string.Join(" | ",scores.Select(x=>$"{x.Bias}: direction {x.DirectionScore:F1}; raw setup {x.Score:F1}; {x.ConfirmationDetail}")),[]);
        var entry=EligibleBias(scores);
        if(entry==null)return new(index,now,scores,"No confirmed eligible bias; raw score, confirmation and independent entry filter: "+string.Join(" | ",scores.Select(x=>$"{x.Bias} direction {x.DirectionScore:F1}, raw setup {x.Score:F1}, confirmed {x.Confirmed}, ceiling {x.EntryCap:F0}: {x.ConfirmationDetail}; {x.Parts[^1].Evidence}")),[]);
        var top=entry.Signal;
        string route=entry.Directional?"strong directional":"standard";
        var (entryScore, early) = EntryConfidence(entry, EligibleBias(priorScores ?? []));
        if (early) route = "early standard, lowest sizing tier";
        if(entryScore<70)return new(index,now,scores,$"{top.Bias} direction {top.DirectionScore:F1}, raw {top.Score:F1} ({route} path); waiting for another completed 5-minute bar with the same eligible bias. Current entry ceiling {top.EntryCap:F0}.",[]);
        double minDelta=MinShortDelta(entryScore), maxDelta=MaxShortDelta(entryScore);
        var candidates=new List<ResearchCandidate>();
        int tested=0,unequal=0,creditRejected=0,lossRejected=0,maxProfitRejected=0,scenarioRejected=0,stressRewardRejected=0;
        decimal? bestScenario=null;
        var strikes=legs.Select(l=>l.Strike).Distinct().Order().ToArray();var step=strikes.Zip(strikes.Skip(1),(x,y)=>y-x).Where(x=>x>0).DefaultIfEmpty(0).Min();if(step<=0)return new(index,now,scores,"Strike spacing unavailable.",[]);
        IEnumerable<ResearchLeg> Shorts(string right,bool atm=false)=>legs.Where(l=>l.Right==right&&(atm?Math.Abs((double)l.Strike-fwd.Value)<= (double)step/2&&Math.Abs(l.Model.Delta)<=.60:Math.Abs(l.Model.Delta)>=minDelta&&Math.Abs(l.Model.Delta)<=maxDelta));
        IEnumerable<ResearchLeg[]> Wings(string right,bool atm=false){foreach(var shortLeg in Shorts(right,atm))foreach(var longLeg in legs.Where(l=>l.Right==right&&l.LotSize==shortLeg.LotSize&& (right=="CE"?l.Strike>shortLeg.Strike:l.Strike<shortLeg.Strike)&&Math.Abs(l.Strike-shortLeg.Strike)<=4*step))yield return [longLeg with{Side="BUY"},shortLeg];}
        void Add(string strategy,ResearchLeg[] l){tested++;var width=Math.Abs(l[0].Strike-l[1].Strike);if(l.Any(x=>x.LotSize!=l[0].LotSize)||l.Length==4&&Math.Abs(l[2].Strike-l[3].Strike)!=width){unequal++;return;}var credit=Credit(l);decimal cost=PaperRoundTripCost;var maxLoss=(width-credit)*l[0].LotSize+cost;var maxProfit=credit*l[0].LotSize-cost;if(credit<=0||credit>=width){creditRejected++;return;}if(maxLoss>Capital){lossRejected++;return;}if(maxProfit<=0){maxProfitRejected++;return;}
            // Scenario, NOT statistical expected return: half ATR favorable directional movement or flat neutral; unchanged IV, time to 15:10.
            double move=top.Bias=="Bullish"?atr*.5:top.Bias=="Bearish"?-atr*.5:0;double dt=Math.Max(0,(new TimeSpan(15,10,0)-now.TimeOfDay).TotalDays)/365;
            double close=l.Sum(x=>{double p=Price(fwd.Value+move,(double)x.Strike,Math.Max(0,years-dt),x.Model.Iv,x.Right=="CE");double half=(double)(x.Ask-x.Bid)/2;return x.Side=="SELL"?p+half:-Math.Max(0,p-half);});decimal scenario=(credit-(decimal)close)*l[0].LotSize-cost;if(!bestScenario.HasValue||scenario>bestScenario.Value)bestScenario=scenario;if(!PositiveScenario(scenario)){scenarioRejected++;return;}var candidate=new ResearchCandidate(index,strategy,expiry,entryScore,l,credit,maxLoss,maxProfit,cost,scenario,StressAtr:atr);var stress=MarketGuard.StressLoss(candidate);
            if(!stress.HasValue||scenario<.05m*stress.Value){stressRewardRejected++;return;}candidates.Add(candidate with{StressLoss=stress});}
        void SearchCondors(double previousLimit = 0)
        {
            var calls = Wings("CE").ToArray();
            foreach (var put in Wings("PE"))
                foreach (var call in calls)
                {
                    if (put[1].Strike >= call[1].Strike) continue;
                    if (Math.Max(Math.Abs(put[1].Model.Delta), Math.Abs(call[1].Model.Delta)) <= previousLimit) continue;
                    Add("IronCondor", [..put, ..call]);
                }
        }
        string searchNote = "";
        if (top.Bias == "Bullish") foreach (var put in Wings("PE")) Add("BullPut", put);
        else if (top.Bias == "Bearish") foreach (var call in Wings("CE")) Add("BearCall", call);
        else
        {
            SearchCondors();
            // A fresh scan prefers the original band. Revalidate an offered spread independently of ranking.
            if (maxDelta == .15 && (candidates.Count == 0 || revalidate?.Strategy == "IronCondor"))
            {
                double previousLimit = maxDelta;
                maxDelta = .20;
                int initialCount = candidates.Count;
                SearchCondors(previousLimit);
                searchNote = $"extended condor search: {initialCount} passed at delta <=0.15, {candidates.Count - initialCount} additional passed up to 0.20; ";
            }
            if (entryScore >= 90)
                foreach (var put in Wings("PE", true))
                    foreach (var call in Wings("CE", true))
                        if (put[1].Strike == call[1].Strike) Add("IronButterfly", [..put, ..call]);
        }
        string StrikeDiagnostics(string right){
            var side=legs.Where(l=>l.Right==right).ToArray();var eligible=Shorts(right).ToArray();var wings=Wings(right).ToArray();
            var nearest=side.OrderBy(l=>Math.Max(0,Math.Max(minDelta-Math.Abs(l.Model.Delta),Math.Abs(l.Model.Delta)-maxDelta))).ThenBy(l=>Math.Abs(Math.Abs(l.Model.Delta)-(minDelta+maxDelta)/2)).Take(3).Select(l=>$"{l.Strike:F0}@{Math.Abs(l.Model.Delta):F3}");
            return $"{right} short strikes in band {eligible.Length}, shorts with hedge {wings.Select(w=>w[1].Token).Distinct().Count()}, nearest strikes(abs delta) [{string.Join(", ",nearest)}]";
        }
        string diagnostics=$"{top.Bias} direction {top.DirectionScore:F1}, raw {top.Score:F1} ({route} path), entry confidence {entryScore:F1}, entry ceiling {top.EntryCap:F0}; option quotes {options.Length}, fresh/depth/spread pass {options.Count(Depth)}, valid IV {legs.Length}; {searchNote}short delta {minDelta:F2}-{maxDelta:F2}; forward {fwd.Value:F2}, liquid strike range {strikes[0]:F0}-{strikes[^1]:F0}, step {step:F0}; {StrikeDiagnostics("PE")}; {StrikeDiagnostics("CE")}; PE wings {Wings("PE").Count()}, CE wings {Wings("CE").Count()}, ATM PE wings {(top.Bias=="Neutral"&&entryScore>=90?Wings("PE",true).Count():0)}, ATM CE wings {(top.Bias=="Neutral"&&entryScore>=90?Wings("CE",true).Count():0)}; combinations tested {tested}; rejected lot/width {unequal}, credit {creditRejected}, max loss {lossRejected}, max profit {maxProfitRejected}, nonpositive scenario {scenarioRejected}, modeled reward/stress {stressRewardRejected}; best scenario INR (excluding fees) {(bestScenario.HasValue?bestScenario.Value.ToString("F2",System.Globalization.CultureInfo.InvariantCulture):"n/a")}; passed {candidates.Count}";
        return new(index,now,scores,(candidates.Count==0?"No spread passed preliminary risk/scenario filters. ":"Candidates are scenarios, not validated expected returns. ")+diagnostics,SelectCandidates(candidates,revalidate));
    }
    public static void SelfTest(){NeutralEntrySelfTest.Run();AuctionEvidence.SelfTest();MarketGuard.SelfTest();TrendEvidence.SelfTest();void Check(bool x,string s){if(!x)throw new Exception(s);}var p=Price(25700,26000,5d/365,.15,true);var fit=Fit(25700,26000,5d/365,p,true);Check(fit!=null&&Math.Abs(fit.Iv-.15)<1e-6,"IV roundtrip");Check(Math.Abs(Price(25700,26000,5d/365,.15,true)-Price(25700,26000,5d/365,.15,false)+300)<1e-6,"parity");Check(Risk(500000)==5000&&Risk(2000000)==20000&&Trailing(500, -1000,100000)==300&&Trailing(1000,300,100000)==850,"risk/trail");Check(Allocation(92)==.75m&&Allocation(69)==0,"allocation");Check(MaxShortDelta(89)==.25&&MaxShortDelta(90)==.35&&MaxShortDelta(95)==.45&&MinShortDelta(95)==.10&&MinShortDelta(88)==.10&&MaxShortDelta(88)==.25,"paper delta tiers and fallback");Check(PositiveScenario(.01m)&&!PositiveScenario(0)&&!PositiveScenario(-1),"positive scenario without percentage hurdle");Check(SizeLimit(2000000,75000,10000,100)==26&&SizeLimit(2000000,75000,1000,4)==4&&SizeLimit(2000000,75000,30000,100)==26&&SizeLimit(2000000,75000,3000000,100)==0,"dynamic sizing limits");Check(DeploymentAllowed(1250000,70)&&DeploymentAllowed(1047095.44m,95)&&!DeploymentAllowed(0,95)&&!DeploymentAllowed(1250001,70)&&DeploymentAllowed(2000000,95)&&!DeploymentAllowed(2000001,95)&&!DeploymentAllowed(1250000,69),"soft deployment target and tier ceiling");Check(DailyFloor(1500000)==-15000&&DailyFloor(0)==0,"daily floor");var mdl=new OptionModel(100,0.01,.2,.2,.01,-1,.1);ResearchLeg[] testLegs=[new(1,"NFO:LONG","PE","BUY",50,65,10,11,mdl),new(2,"NFO:SHORT","PE","SELL",100,65,30,31,mdl)];var one=new ResearchCandidate("NIFTY","BullPut",new DateOnly(2026,12,8),95,testLegs,19,2015,1235,PaperRoundTripCost,100);var fourth=one with{ScenarioProfit=1,Legs=[testLegs[0] with{Token=3},testLegs[1]]};
        ResearchCandidate[] ranked=[one with{ScenarioProfit=400},one with{ScenarioProfit=300},one with{ScenarioProfit=200},fourth];
        Check(Math.Abs(Fade(19.9,18,28)-Fade(20.1,18,28))<.021,"ADX no threshold cliff");
        Check(Fade(28,18,28)==0&&Fade(18,18,28)==1&&Band(50,32,43,57,68)==1&&Band(70,32,43,57,68)==0,"graded evidence bounds");
        SignalScore[] Scores(double n,double completeness=100,string bias="Neutral")=>[new(bias,n,[new("test",n,completeness,"test")],true),new(bias=="Neutral"?"Bullish":"Neutral",40,[],true),new("Bearish",30,[],true)];
        double PersistentConfidence(SignalScore[] current, SignalScore[] prior) =>
            EligibleBias(current) is {} entry ? EntryConfidence(entry, EligibleBias(prior)).Confidence : 0;
        var nifty = Scores(79.2);
        nifty[0] = nifty[0] with { DirectionScore = 91.9, EntryCap = 89 };
        Check(EntryConfidence(EligibleBias(nifty)!, null) == (74, true), "reported NIFTY setup can search spreads immediately");
        Check(EntryConfidence(EligibleBias(nifty)!, EligibleBias(nifty)) == (79.2, false), "two qualifying bars use normal sizing");
        Check(PersistentConfidence(nifty, Scores(95,100,"Bullish")) == 0, "eligible opposing bias requires a second bar");
        foreach (var weaker in new[] { nifty[0] with { DirectionScore = 89.9 }, nifty[0] with { Score = 74.9 },
            nifty[0] with { EntryCap = 79 }, nifty[0] with { Confirmed = false }, nifty[0] with { EntryCap = 0 } })
            Check(PersistentConfidence([weaker, nifty[1], nifty[2]], []) == 0, "early entry floors and veto");
        Check(PersistentConfidence([nifty[0], nifty[1] with { Score = 60 }, nifty[2]], []) == 0, "early entry requires standard lead");
        foreach (string bias in new[] { "Bullish", "Bearish" })
        {
            var other = bias == "Bullish" ? "Bearish" : "Bullish";
            Check(PersistentConfidence([nifty[0] with { Bias = bias }, nifty[1] with { Bias = "Neutral" },
                nifty[2] with { Bias = other }], []) == 74, "early entry applies to both directional regimes");
        }
        var bar=new DateTimeOffset(2026,12,7,10,0,0,Technical.Offset);var memory=new ConfidenceHistory();
        var flat = Enumerable.Range(0,6).Select(i => new Candle(bar.AddMinutes((i-5)*5),101,103,100,102,50)).ToArray();
        var recentThree = flat[^3..];
        Check(BalancedAtVwap(recentThree,bar,100,103,10) && !BalancedAtVwap(recentThree[1..],bar,100,103,10),
            "three completed bars are sufficient for session balance, two are insufficient");
        Check(!BalancedAtLocalVwap([recentThree[0] with { Start=bar.AddMinutes(-15) },..recentThree[1..]],bar,120,102,10)
            && !BalancedAtLocalVwap(recentThree,bar,130,102,10)
            && !BalancedAtLocalVwap([..recentThree[..2],recentThree[2] with { High=116 }],bar,120,102,10),
            "local balance excludes gaps, excessive session extension and wide ranges");
        Check(BalancedAtVwap(flat,bar,100,103,10), "one-sided tight range near VWAP confirms");
        Check(!BalancedAtVwap(flat,bar,100,107,10)
            && !BalancedAtVwap([..flat[..5],flat[5] with {Close=94}],bar,100,101,10)
            && !BalancedAtVwap([flat[0] with {Start=flat[0].Start.AddMinutes(-5)},..flat[1..]],bar,100,101,10)
            && !BalancedAtVwap([..flat[..5],flat[5] with {Volume=0}],bar,100,101,10),
            "live departure, directional drift, gaps and missing volume block balance");
        Check(EligibleBias(Scores(58).Select(x=>x with{DirectionScore=100}).ToArray())==null,"direction strength cannot authorize entry");
        Check(PersistentConfidence(Scores(95),memory.Prior(bar))==0,"first observation cannot enter");memory.Observe(bar,Scores(88));
        Check(PersistentConfidence(Scores(95),memory.Prior(bar))==0,"same bar cannot count twice");
        memory.Observe(bar,[]);
        Check(PersistentConfidence(Scores(95),memory.Prior(bar.AddMinutes(5)))==88,"unavailable same-bar refresh preserves the scored observation");
        memory.Observe(bar.AddMinutes(5),[]);
        Check(memory.Prior(bar.AddMinutes(10)).Length==0,"unavailable following bar cannot bridge a gap");
        Check(PersistentConfidence(Scores(95).Select(x=>x with{EntryCap=79}).ToArray(),Scores(95))==79,"independent ceiling across persistence");
        Check(PersistentConfidence(Scores(95).Select(x=>x with{EntryCap=0}).ToArray(),Scores(95))==0,"veto cannot be overridden");
        Check(PersistentConfidence(Scores(95,90),Scores(95))==89,"high confidence coverage cap");
        Check(PersistentConfidence(Scores(95),Scores(95))==95&&PersistentConfidence(Scores(95),Scores(65))==0&&PersistentConfidence(Scores(95),Scores(95,100,"Bullish"))==0,"high evidence, weak evidence, regime switch");
        SignalScore[] StrongDirection(string bias, double direction=85, double setup=64, double cap=100, bool confirmed=true)
            => [new(bias,setup,[new("test",setup,90,"test")],confirmed,cap,direction),
                new("Neutral",56,[],true,DirectionScore:70),
                new(bias=="Bullish"?"Bearish":"Bullish",32,[],true,DirectionScore:32)];
        var strongBull=StrongDirection("Bullish");
        var strongBear=StrongDirection("Bearish");
        Check(PersistentConfidence(strongBull,StrongDirection("Bullish",80,60))==74
            && PersistentConfidence(strongBear,strongBear)==74,"strong directional entry for either bias at the lowest size tier");
        Check(PersistentConfidence(strongBull,Scores(90,100,"Bullish"))==74,"same bias can qualify through different paths");
        Check(PersistentConfidence(strongBull,[])==0 && PersistentConfidence(strongBull,strongBear)==0,
            "strong directional entry still needs two matching bars");
        Check(PersistentConfidence(StrongDirection("Bullish",79),strongBull)==0
            && PersistentConfidence(StrongDirection("Bullish",setup:59),strongBull)==0
            && PersistentConfidence(StrongDirection("Bullish",cap:0),strongBull)==0
            && PersistentConfidence(StrongDirection("Bullish",confirmed:false),strongBull)==0,
            "direction threshold, setup floor, veto and confirmation");
        Check(PersistentConfidence(StrongDirection("Bullish",cap:72),strongBull)==72
            && PersistentConfidence([strongBull[0],strongBull[1] with{DirectionScore=76},strongBull[2]],strongBull)==0,
            "directional ceiling and separation from competing regimes");
        Check(memory.Prior(bar.AddMinutes(10)).Length==0,"missing bar cannot count");memory.Observe(bar.AddMinutes(5),Scores(92));Check(PersistentConfidence(Scores(94),memory.Prior(bar.AddMinutes(5)))==88,"prior remains distinct during revalidation");
        Check(SelectCandidates(ranked).Length==3&&!SelectCandidates(ranked).Any(x=>SameSpread(x,fourth)),"ordinary top-three ranking");
        Check(SelectCandidates(ranked,fourth).Single()==fourth,"exact spread revalidation outside top three");
        Check(SelectCandidates(ranked,fourth with{Expiry=fourth.Expiry.AddDays(7)}).Length==0,"reject changed expiry");
        Check(DeploymentAllowed(1500000,83)&&!DeploymentAllowed(1650000,83),"latest confidence tier ceiling");
        var two=Size(one,2);Check(two.Quantity==130&&two.Cost==0&&two.ScenarioProfit==200&&two.MaxLoss==4030,"fee-free size quantities and totals");Check(Pnl(two,testLegs)==-260,"two-lot initial bid/ask spread remains");var marks=new[]{testLegs[0] with{Bid=9,Ask=10},testLegs[1] with{Bid=24,Ask=25}};Check(Pnl(two,marks)==390,"two-lot marked PnL excluding fees");var twelve=Size(one,12);Check(twelve.Quantity==780&&twelve.Cost==0&&Pnl(twelve,testLegs)==-1560&&Pnl(twelve,marks)==2340,"12-lot fee-free PnL");Check(Pnl(two with{Cost=400},marks)==-10,"stored legacy cost still honored");Console.WriteLine("Research self-tests passed.");}
}
