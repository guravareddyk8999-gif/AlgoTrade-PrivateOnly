// Research only. Broker minute history is authoritative; sampled live bars are never used as complete history.
record Candle(DateTimeOffset Start,double Open,double High,double Low,double Close,long Volume);
record IndicatorView(int Minutes,int Count,DateTimeOffset? LastStart,double? Close,double? Ema20,double? Ema50,double? Rsi14,double? Atr14,double? Adx14,double? BbMid,double? BbUpper,double? BbLower,Candle[] Recent);
static class Technical
{
    public static readonly TimeSpan Offset=TimeSpan.FromMinutes(330), Open=new(9,15,0), Close=new(15,30,0);
    public static DateTimeOffset Ist(DateTimeOffset t)=>t.ToOffset(Offset);
    // Before the first completed session minute, request only earlier-session history.
    public static (DateTimeOffset From,DateTimeOffset To,bool Reuse) HistoryWindow(DateTimeOffset now,bool canReuse){
        now=Ist(now);var open=new DateTimeOffset(now.Date+Open,Offset);
        var reuse=canReuse&&now>=open.AddMinutes(1)&&now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        var from=reuse?open:new DateTimeOffset(now.Date.AddDays(-21)+Open,Offset);
        var to=now<open.AddMinutes(1)?new DateTimeOffset(now.Date.AddDays(-1)+Close,Offset):now;
        return(from,to,reuse);
    }
    public static bool InSession(DateTimeOffset t)=>Ist(t).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)&&Ist(t).TimeOfDay>=Open&&Ist(t).TimeOfDay<Close;
    public static DateTimeOffset Bucket(DateTimeOffset t,int minutes){t=Ist(t);var n=(int)(t.TimeOfDay-Open).TotalMinutes;return new DateTimeOffset(t.Date+Open+TimeSpan.FromMinutes(n/minutes*minutes),Offset);}
    public static Candle[] Clean(IEnumerable<Candle> bars,DateTimeOffset now)=>bars.Where(c=>InSession(c.Start)&&c.Start.AddMinutes(1)<=now&&c.Start.Second==0&&c.Start.Millisecond==0&&new[]{c.Open,c.High,c.Low,c.Close}.All(x=>double.IsFinite(x)&&x>0)&&c.High>=Math.Max(c.Open,c.Close)&&c.Low<=Math.Min(c.Open,c.Close)&&c.Volume>=0).GroupBy(c=>c.Start).Where(g=>g.Distinct().Count()==1).Select(g=>g.First() with{Start=Ist(g.Key)}).OrderBy(c=>c.Start).ToArray();
    public static Candle[] Aggregate(Candle[] bars,int minutes)=>bars.GroupBy(c=>Bucket(c.Start,minutes)).OrderBy(g=>g.Key).Where(g=>g.Count()==minutes&&g.Min(c=>c.Start)==g.Key&&g.Max(c=>c.Start)==g.Key.AddMinutes(minutes-1)).Select(g=>{var a=g.OrderBy(c=>c.Start).ToArray();return new Candle(g.Key,a[0].Open,a.Max(c=>c.High),a.Min(c=>c.Low),a[^1].Close,a.Sum(c=>c.Volume));}).ToArray();
    // Do not silently bridge intraday missing buckets. Overnight and normal session transitions permitted.
    public static Candle[] ContiguousSuffix(Candle[] a,int n){int i=a.Length-1;while(i>0){var prev=a[i-1].Start;var next=a[i].Start;if(prev.Date==next.Date?next-prev!=TimeSpan.FromMinutes(n):prev.TimeOfDay!=Open+TimeSpan.FromMinutes((375/n-1)*n)||next.TimeOfDay!=Open)break;i--;}return a.Skip(Math.Max(0,i)).ToArray();}
    public static double? Ema(double[] v,int n){if(v.Length<n)return null;double e=v.Take(n).Average(),k=2d/(n+1);foreach(var x in v.Skip(n))e+=(x-e)*k;return e;}
    public static double? Wilder(double[] v,int n){if(v.Length<n)return null;double s=v.Take(n).Average();foreach(var x in v.Skip(n))s+=(x-s)/n;return s;}
    public static double? Rsi(double[] v,int n=14){var d=v.Zip(v.Skip(1),(a,b)=>b-a).ToArray();var u=Wilder(d.Select(x=>Math.Max(0,x)).ToArray(),n);var l=Wilder(d.Select(x=>Math.Max(0,-x)).ToArray(),n);if(u==null||l==null)return null;if(l==0)return u==0?50:100;return 100-100/(1+u.Value/l.Value);}
    public static (double? Atr,double? Adx) Trend(Candle[] a,int n=14){var tr=new List<double>();var plus=new List<double>();var minus=new List<double>();for(int i=1;i<a.Length;i++){var p=a[i-1];var c=a[i];tr.Add(Math.Max(c.High-c.Low,Math.Max(Math.Abs(c.High-p.Close),Math.Abs(c.Low-p.Close))));double up=c.High-p.High,down=p.Low-c.Low;plus.Add(up>down&&up>0?up:0);minus.Add(down>up&&down>0?down:0);}if(tr.Count<n)return(null,null);double t=tr.Take(n).Average(),u=plus.Take(n).Average(),d=minus.Take(n).Average();List<double> dx=[];for(int i=n-1;i<tr.Count;i++){if(i>=n){t+=(tr[i]-t)/n;u+=(plus[i]-u)/n;d+=(minus[i]-d)/n;}dx.Add(t==0||u+d==0?0:100*Math.Abs(u-d)/(u+d));}return(t,Wilder(dx.ToArray(),n));}
    public static IndicatorView Describe(Candle[] bars,int n){var a=ContiguousSuffix(Aggregate(bars,n),n);var v=a.Select(x=>x.Close).ToArray();var trend=Trend(a);double? mid=null,upper=null,lower=null;if(v.Length>=20){var w=v.TakeLast(20).ToArray();mid=w.Average();var sd=Math.Sqrt(w.Select(x=>Math.Pow(x-mid.Value,2)).Average());upper=mid+2*sd;lower=mid-2*sd;}return new(n,a.Length,a.LastOrDefault()?.Start,a.LastOrDefault()?.Close,Ema(v,20),Ema(v,50),Rsi(v),trend.Atr,trend.Adx,mid,upper,lower,a.TakeLast(40).ToArray());}
    public static double? SessionVwap(Candle[] bars){if(bars.Length==0)return null;var a=bars.Where(x=>x.Start.Date==bars[^1].Start.Date).ToArray();if(a[0].Start.TimeOfDay!=Open||a[^1].Start-a[0].Start!=TimeSpan.FromMinutes(a.Length-1)||a.Sum(x=>x.Volume)<=0)return null;return a.Sum(x=>(x.High+x.Low+x.Close)/3*x.Volume)/a.Sum(x=>x.Volume);}
    public static void SelfTest(){void Check(bool b,string name){if(!b)throw new Exception("Failed: "+name);}var start=new DateTimeOffset(2026,9,16,9,15,0,Offset);var a=Enumerable.Range(0,60).Select(i=>new Candle(start.AddMinutes(i),100+i,101+i,99+i,100+i,10)).ToArray();Check(Ema(new double[]{1,2,3,4,5},3)==4,"EMA");Check(Rsi(a.Select(x=>x.Close).ToArray())==100,"RSI rising");Check(Rsi(Enumerable.Repeat(5d,20).ToArray())==50,"RSI flat");var t=Trend(a);Check(t.Atr==2&&t.Adx==100,"ATR ADX");Check(Aggregate(a,5).Length==12&&Aggregate(a,30)[0].Start==start&&Aggregate(a,5)[0].Volume==50,"session buckets");Check(Aggregate(a.Where((x,i)=>i!=3).ToArray(),5).Length==11,"missing minute");Check(Clean(a,start.AddMinutes(10)).Length==10,"exclude open bar");Check(SessionVwap(a)==129.5,"VWAP");Check(SessionVwap(a.Skip(1).ToArray())==null,"VWAP gap");Check(Describe(a,5).Ema20==null,"warmup");var pre=new DateTimeOffset(2026,12,7,8,51,0,Offset);var w=HistoryWindow(pre,true);Check(!w.Reuse&&w.From<w.To&&w.To.Date==pre.Date.AddDays(-1),"preopen cached refresh");var atOpen=HistoryWindow(new DateTimeOffset(pre.Date+Open,Offset),true);Check(!atOpen.Reuse&&atOpen.From<atOpen.To,"opening boundary");var after=HistoryWindow(new DateTimeOffset(pre.Date+Open+TimeSpan.FromMinutes(1),Offset),true);Check(after.Reuse&&after.From<after.To,"regular cached refresh");Console.WriteLine("Technical self-tests passed.");}
}
record TechnicalSnapshot(string Index,DateTimeOffset AsOf,string SpotSymbol,string FutureSymbol,string SessionDate,DateTimeOffset LastCompletedEnd,bool Fresh,int SpotMinutes,int FutureMinutes,bool OpeningRangeReady,double? OpeningHigh,double? OpeningLow,double? FutureVwap,DateTimeOffset? FutureLastEnd,IndicatorView[] Frames,string Notice,Candle[] FutureFive,double? TimeMatchedRvol=null);
sealed class TechnicalService(KiteReadOnly kite)
{
    readonly SemaphoreSlim refresh=new(1,1); readonly Dictionary<string,(DateTimeOffset Time,TechnicalSnapshot Data,Candle[] Spot,Candle[] Future)> cache=new();
    public async Task<TechnicalSnapshot> Refresh(string index,CancellationToken ct){await refresh.WaitAsync(ct);try{
        if(cache.TryGetValue(index,out var old)&&DateTimeOffset.UtcNow-old.Time<TimeSpan.FromSeconds(25))return old.Data;
        var now=Technical.Ist(DateTimeOffset.UtcNow);
        var spot=await kite.ResolveHistory(index,false,ct);var future=await kite.ResolveHistory(index,true,ct);
        bool canReuse=old.Data!=null&&old.Data.AsOf.Date==now.Date&&old.Data.SpotSymbol==spot.Symbol&&old.Data.FutureSymbol==future.Symbol;
        var (from,to,reuse)=Technical.HistoryWindow(now,canReuse);
        var a=Technical.Clean(await kite.MinuteHistory(spot.Token,from,to,ct),now);await Task.Delay(500,ct);var f=Technical.Clean(await kite.MinuteHistory(future.Token,from,to,ct),now);
        if(reuse){a=old.Spot.Where(c=>c.Start.Date<now.Date).Concat(a).ToArray();f=old.Future.Where(c=>c.Start.Date<now.Date).Concat(f).ToArray();}
        if(a.Length==0)throw new InvalidOperationException("No completed regular-session spot candles returned.");
        var day=a[^1].Start.Date;var session=a.Where(x=>x.Start.Date==day).ToArray();var opening=session.Where(x=>x.Start.TimeOfDay<Technical.Open+TimeSpan.FromMinutes(30)).ToArray();bool rangeReady=opening.Length==30&&opening[0].Start.TimeOfDay==Technical.Open&&opening[^1].Start.TimeOfDay==Technical.Open+TimeSpan.FromMinutes(29);
        var futureSession=f.Where(x=>x.Start.Date==day).ToArray();var lastBar=a[^1].Start.AddMinutes(1);bool fresh=Technical.InSession(now)&&lastBar.Date==now.Date&&(now-lastBar).TotalSeconds is >=0 and <=120;
        var futureFive=Technical.Aggregate(f,5);var timeRvol=futureFive.LastOrDefault() is {} latestFuture?MarketGuard.TimeMatchedVolume(futureFive,latestFuture.Start):null;
        var data=new TechnicalSnapshot(index,now,spot.Symbol,future.Symbol,day.ToString("yyyy-MM-dd"),lastBar,fresh,a.Length,f.Length,rangeReady,rangeReady?(double?)opening.Max(x=>x.High):null,rangeReady?(double?)opening.Min(x=>x.Low):null,Technical.SessionVwap(futureSession),futureSession.LastOrDefault()?.Start.AddMinutes(1),new[]{1,5,15,30}.Select(n=>Technical.Describe(a,n)).ToArray(),"Completed broker historical candles; approximate futures VWAP.",futureFive.TakeLast(30).ToArray(),timeRvol);cache[index]=(DateTimeOffset.UtcNow,data,a,f);return data;
    }finally{refresh.Release();}}
}
