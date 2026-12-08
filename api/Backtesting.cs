using System.Text.Json;

record BacktestRequest(string Index,DateOnly From,DateOnly To,string Mode,int LotSize=65,decimal Margin=50000,decimal Costs=200,double Slippage=0.5,int TenorDays=3);
record BacktestSignal(DateOnly Date,DateTimeOffset SignalTime,string Bias,int Score,double Entry,double Exit,double Change,double Atr,bool Correct);
record BacktestTrade(DateOnly Date,DateTimeOffset Entry,DateTimeOffset Exit,string Strategy,int Score,string Strikes,decimal Credit,decimal NetPnl,string Reason,decimal Peak,decimal Worst);
record BacktestReport(BacktestRequest Settings,int SpotBars,int VixBars,DateOnly? FirstObserved,DateOnly? LastObserved,int Sessions,int CompleteSessions,int IncompleteSessions,int NoSignalDays,int RejectedTrades,int RiskSkippedDays,BacktestSignal[] Signals,BacktestTrade[] Trades,decimal NetPnl,decimal MaxMarkedDrawdown,object[] Monthly,string Notice);

static class HistoricalReplay
{
    public static readonly TimeSpan EntryStart=new(9,45,0), EntryEnd=new(11,45,0), ExitTime=new(15,10,0);
    public static (string Bias,int Score) Score(Candle[] bars,double hi,double lo){
        if(bars.Length<51)return("None",0);
        var a=bars[^1];var b=bars[^2];if(a.Start-b.Start!=TimeSpan.FromMinutes(5))return("None",0);
        var closes=bars.Select(x=>x.Close).ToArray();var ema=Technical.Ema(closes,20)!.Value;var prev=Technical.Ema(closes[..^1],20)!.Value;var rsi=Technical.Rsi(closes)!.Value;var trend=Technical.Trend(bars);if(trend.Adx is not {} adx)return("None",0);
        var last=closes.TakeLast(20).ToArray();double mid=last.Average(),band=4*Math.Sqrt(last.Select(x=>Math.Pow(x-mid,2)).Average());var prior=closes.Skip(closes.Length-21).Take(20).ToArray();double pm=prior.Average(),pb=4*Math.Sqrt(prior.Select(x=>Math.Pow(x-pm,2)).Average());
        bool up=a.Close>hi&&b.Close>hi,down=a.Close<lo&&b.Close<lo,inside=a.Close>=lo&&a.Close<=hi&&b.Close>=lo&&b.Close<=hi;
        int Points(bool x,int n)=>x?n:0;
        int u=Points(a.Close>ema,30)+Points(ema>prev,20)+Points(up,25)+Points(rsi>=55&&rsi<=75,15)+Points(adx>=25,10);
        int d=Points(a.Close<ema,30)+Points(ema<prev,20)+Points(down,25)+Points(rsi>=25&&rsi<=45,15)+Points(adx>=25,10);
        int z=Points(inside,30)+Points(adx<20,25)+Points(rsi>=40&&rsi<=60,15)+Points(Math.Abs(a.Close-mid)<=band/4,15)+Points(band<=pb,15);
        var rank=new[]{(Bias:"Bullish",Score:u,Confirmed:up),(Bias:"Bearish",Score:d,Confirmed:down),(Bias:"Neutral",Score:z,Confirmed:inside&&adx<20)}.OrderByDescending(x=>x.Score).ToArray();
        return rank[0].Confirmed&&rank[0].Score>=70&&rank[0].Score-rank[1].Score>=20?(rank[0].Bias,rank[0].Score):("None",rank[0].Score);
    }
    record Wing(double Strike,bool Call,bool Sell);
    static Wing[] Wings(string bias,double f,string index){double step=index=="NIFTY"?50:100,width=index=="NIFTY"?100:300,dist=index=="NIFTY"?200:600;double p=Math.Floor((f-dist)/step)*step,c=Math.Ceiling((f+dist)/step)*step;
        Wing[] put=[new(p-width,false,false),new(p,false,true)];Wing[] call=[new(c+width,true,false),new(c,true,true)];return bias=="Bullish"?put:bias=="Bearish"?call:put.Concat(call).ToArray();}
    static decimal Credit(Wing[] legs,double f,double v,double t,double slip,bool entry)=>legs.Sum(l=>{double px=Quant.Price(f,l.Strike,t,v,l.Call);bool selling=entry?l.Sell:!l.Sell;return (decimal)(selling?Math.Max(0,px-slip):-(px+slip));});
    public static BacktestReport Run(BacktestRequest q,Candle[] spot,Candle[] vix,CancellationToken ct){
        var all=Technical.Aggregate(spot,5);var vol=vix.ToDictionary(x=>x.Start);var signals=new List<BacktestSignal>();var trades=new List<BacktestTrade>();int sessions=0,complete=0,incomplete=0,noSignal=0,rejected=0,riskSkipped=0;decimal equity=0,peakEquity=0,drawdown=0;int consecutive=0;var dayLoss=new Dictionary<DateOnly,decimal>();
        foreach(var group in spot.GroupBy(x=>DateOnly.FromDateTime(x.Start.Date)).Where(g=>g.Key>=q.From&&g.Key<=q.To)){
            ct.ThrowIfCancellationRequested();sessions++;var date=group.Key;var a=group.OrderBy(x=>x.Start).ToArray();if(a.Length!=375||a[0].Start.TimeOfDay!=Technical.Open||a[^1].Start.TimeOfDay!=Technical.Close-TimeSpan.FromMinutes(1)||a[^1].Start-a[0].Start!=TimeSpan.FromMinutes(374)){incomplete++;continue;}complete++;
            double hi=a.Take(30).Max(x=>x.High),lo=a.Take(30).Min(x=>x.Low);var dayStart=a[0].Start;var exitBar=a.First(x=>x.Start.TimeOfDay==ExitTime);
            var first=Array.FindIndex(all,x=>x.Start>=dayStart);if(first<0){noSignal++;continue;} BacktestSignal? signal=null;
            for(int i=first;i<all.Length&&all[i].Start.Date==dayStart.Date;i++){
                var t=all[i].Start.AddMinutes(5);if(t.TimeOfDay<EntryStart||t.TimeOfDay>=EntryEnd)continue;
                // Only completed bars, including earlier sessions for warm-up; never use the signal's future bar.
                var history=Technical.ContiguousSuffix(all.Skip(Math.Max(0,i-399)).Take(Math.Min(i+1,400)).ToArray(),5);var sc=Score(history,hi,lo);if(sc.Bias=="None")continue;
                var atr=Technical.Trend(history).Atr;if(atr is not >0)continue;var entry=a.FirstOrDefault(x=>x.Start==t);if(entry==null)continue;double change=exitBar.Open-entry.Open;bool correct=sc.Bias=="Bullish"?change>0:sc.Bias=="Bearish"?change<0:Math.Abs(change)<=atr.Value;
                signal=new(date,t,sc.Bias,sc.Score,entry.Open,exitBar.Open,change,atr.Value,correct);signals.Add(signal);break;
            }
            if(signal==null){noSignal++;continue;}if(q.Mode!="Theoretical")continue;
            var week=date.AddDays(-((int)date.DayOfWeek+6)%7);var month=new DateOnly(date.Year,date.Month,1);
            decimal losses(DateOnly start)=>dayLoss.Where(x=>x.Key>=start).Sum(x=>x.Value);
            decimal remaining=Math.Min(12500m,Math.Min(37500m+losses(week),75000m+losses(month)));
            if(consecutive>=3||remaining<=0){riskSkipped++;continue;}
            var entryTime=signal.SignalTime;var optionLegs=Wings(signal.Bias,signal.Entry,q.Index);var expiry=entryTime.AddDays(q.TenorDays);double Years(DateTimeOffset t)=>(expiry-t).TotalDays/365;
            if(!vol.TryGetValue(entryTime,out var vv)||vv.Open<=0){rejected++;continue;}
            decimal credit=Credit(optionLegs,signal.Entry,vv.Open/100,Years(entryTime),q.Slippage,true),width=(decimal)Math.Abs(optionLegs[0].Strike-optionLegs[1].Strike),cost=q.Costs*optionLegs.Length/2,stop=Math.Min(Quant.Risk(q.Margin),remaining);
            decimal maximumLoss=(width-credit)*q.LotSize+cost;
            decimal firstMark=(credit+Credit(optionLegs,signal.Entry,vv.Open/100,Years(entryTime),q.Slippage,false))*q.LotSize-cost;
            if(credit<=0||credit>=width||maximumLoss>remaining||credit*q.LotSize-cost<q.Margin*.005m||firstMark<=-stop||q.Margin>2500000m*Quant.Allocation(signal.Score)){rejected++;continue;}
            // Require full synchronized VIX minute history for the remainder; do not silently substitute prices.
            var marks=a.Where(x=>x.Start>=entryTime&&x.Start.TimeOfDay<=ExitTime).ToArray();if(marks.Any(x=>!vol.TryGetValue(x.Start,out var v)||v.Open<=0||v.Close<=0)){rejected++;continue;}
            decimal peak=firstMark,worst=firstMark,floor=-stop;string? trigger=null;BacktestTrade? done=null;
            void Track(decimal p){peakEquity=Math.Max(peakEquity,equity+p);drawdown=Math.Max(drawdown,peakEquity-equity-p);peak=Math.Max(peak,p);worst=Math.Min(worst,p);}
            Track(firstMark);
            foreach(var bar in marks){var v=vol[bar.Start];
                if(trigger!=null||bar.Start.TimeOfDay>=ExitTime){decimal pnl=(credit+Credit(optionLegs,bar.Open,v.Open/100,Years(bar.Start),q.Slippage,false))*q.LotSize-cost;Track(pnl);done=new(date,entryTime,bar.Start,signal.Bias=="Bullish"?"BullPut":signal.Bias=="Bearish"?"BearCall":"IronCondor",signal.Score,string.Join(" / ",optionLegs.Select(l=>$"{(l.Sell?"SELL":"BUY")} {l.Strike} {(l.Call?"CE":"PE")}")),credit,pnl,trigger??"TimeExit",peak,worst);break;}
                decimal mark=(credit+Credit(optionLegs,bar.Close,v.Close/100,Years(bar.Start.AddMinutes(1)),q.Slippage,false))*q.LotSize-cost;Track(mark);floor=Quant.Trailing(peak,floor,q.Margin);if(mark<=floor)trigger=peak>=q.Margin*.005m?"TrailingStop":"InitialStop";
            }
            if(done!=null){trades.Add(done);equity+=done.NetPnl;dayLoss[date]=Math.Min(0,done.NetPnl);consecutive=done.NetPnl<0?consecutive+1:0;}
        }
        var observed=spot.Select(x=>DateOnly.FromDateTime(x.Start.Date)).Where(x=>x>=q.From&&x<=q.To).Distinct().Order().ToArray();
        var monthNames=new List<string>();for(var m=new DateOnly(q.From.Year,q.From.Month,1);m<=q.To;m=m.AddMonths(1))monthNames.Add(m.ToString("yyyy-MM"));
        var months=monthNames.Select(m=>{var ss=signals.Where(x=>x.Date.ToString("yyyy-MM")==m).ToArray();var tt=trades.Where(x=>x.Date.ToString("yyyy-MM")==m).ToArray();return (object)new{month=m,observedSessions=observed.Count(x=>x.ToString("yyyy-MM")==m),signals=ss.Length,correct=ss.Count(x=>x.Correct),trades=tt.Length,netPnl=tt.Sum(x=>x.NetPnl)};}).ToArray();
        return new(q,spot.Count(x=>DateOnly.FromDateTime(x.Start.Date)>=q.From),vix.Count(x=>DateOnly.FromDateTime(x.Start.Date)>=q.From),observed.Length>0?(DateOnly?)observed[0]:null,observed.Length>0?(DateOnly?)observed[^1]:null,sessions,complete,incomplete,noSignal,rejected,riskSkipped,signals.ToArray(),trades.ToArray(),equity,drawdown,months,"Reduced spot-only score (not live V7.1 confidence). First signal per complete regular session; directional test includes expiry days. Neutral correct = within one signal ATR by 15:10. Theoretical mode: synthetic constant initial tenor, fixed lot/margin/costs, spot as forward and VIX as IV; no actual option chain, historical expiry/lot-size or margin data. Ex-post data-quality exclusion: incomplete spot sessions and theoretical runs with missing VIX marks are omitted, not counted as winners. Minute-close triggers, next-minute open fills. No intraminute drawdown or real profitability claims.");
    }
    public static void SelfTest(){var start=new DateTimeOffset(2026,9,16,9,15,0,Technical.Offset);var a=Enumerable.Range(0,375).Select(i=>new Candle(start.AddMinutes(i),100+i,101+i,99+i,100+i,0)).ToArray();var req=new BacktestRequest("NIFTY",new(2026,9,16),new(2026,9,16),"Directional");var r=Run(req,a,[],CancellationToken.None);if(r.Sessions!=1||r.CompleteSessions!=1||r.Trades.Length!=0)throw new Exception("Replay coverage failed");var missing=Run(req,a.Skip(1).ToArray(),[],CancellationToken.None);if(missing.IncompleteSessions!=1||missing.Signals.Length!=0)throw new Exception("Replay gap failed");Console.WriteLine("Historical replay self-tests passed.");}
}

sealed class BacktestService(KiteReadOnly kite,IWebHostEnvironment env,IHostApplicationLifetime lifetime){
    readonly object gate=new();string status="Idle",detail="No run started";int completed,total;BacktestReport? report;CancellationTokenSource? cancel;
    string Root=>Path.Combine(env.ContentRootPath,"data","backtesting");
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public object Read(bool includeReport=true){lock(gate)return new{status,detail,completed,total,report=includeReport?report:null};}
    public object Previous(){var path=Path.Combine(Root,"last-report.json");if(!File.Exists(path))throw new InvalidOperationException("No saved replay report yet.");return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));}
    public object Start(BacktestRequest q){lock(gate){if(status=="Running")throw new InvalidOperationException("A backtest is already running.");var now=Technical.Ist(DateTimeOffset.UtcNow);if(Technical.InSession(now))throw new InvalidOperationException("Run historical downloads outside market hours to avoid competing with paper trading.");if(q.Index is not("NIFTY" or "SENSEX")||q.Mode is not("Directional" or "Theoretical")||q.From>q.To||q.To>=DateOnly.FromDateTime(now.Date)||q.To.DayNumber-q.From.DayNumber>750||q.From.Year<2015||q.LotSize is <1 or >1000||q.Margin<=0||q.Margin>2000000||q.Costs<0||q.Costs>5000||!double.IsFinite(q.Slippage)||q.Slippage<0||q.Slippage>20||q.TenorDays is <1 or >14)throw new InvalidOperationException("Invalid dates or model settings. Use up to 751 completed calendar days.");status="Running";detail="Preparing history";report=null;completed=0;total=0;cancel?.Dispose();cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);var token=cancel.Token;_ = Task.Run(()=>Run(q,token));return Read();}}
    public object Cancel(){lock(gate){cancel?.Cancel();return Read();}}
    async Task Run(BacktestRequest q,CancellationToken ct){try{Directory.CreateDirectory(Root);var start=q.From.AddDays(-21);var parts=new List<(DateOnly A,DateOnly B)>();for(var a=start;a<=q.To;){var b=a.AddDays(29);if(b>q.To)b=q.To;parts.Add((a,b));a=b.AddDays(1);}lock(gate)total=parts.Count*(q.Mode=="Theoretical"?2:1);
        async Task<Candle[]> Load(string name,long token){List<Candle> rows=[];foreach(var part in parts){ct.ThrowIfCancellationRequested();if(Technical.InSession(DateTimeOffset.UtcNow))throw new InvalidOperationException("Market opened. Retry outside market hours; completed chunks are retained.");var path=Path.Combine(Root,$"{name}-{part.A:yyyyMMdd}-{part.B:yyyyMMdd}.json");Candle[] bars;if(File.Exists(path)){bars=JsonSerializer.Deserialize<Candle[]>(await File.ReadAllTextAsync(path,ct),Json)??throw new InvalidOperationException("Invalid history cache. Remove the affected chunk and retry.");}else{var from=new DateTimeOffset(part.A.ToDateTime(TimeOnly.MinValue),Technical.Offset);var to=new DateTimeOffset(part.B.ToDateTime(new TimeOnly(23,59,59)),Technical.Offset);bars=await kite.MinuteHistory(token,from,to,ct);bars=Technical.Clean(bars,to.AddSeconds(1));if(bars.Length>0){await File.WriteAllTextAsync(path+".tmp",JsonSerializer.Serialize(bars,Json),ct);File.Move(path+".tmp",path,true);}}rows.AddRange(bars);lock(gate){completed++;detail=$"{name}: {part.A:yyyy-MM-dd} – {part.B:yyyy-MM-dd} ({bars.Length} bars)";}}return Technical.Clean(rows,DateTimeOffset.UtcNow);}
        var spot=await Load(q.Index,(await kite.ResolveHistory(q.Index,false,ct)).Token);Candle[] vix=q.Mode=="Theoretical"?await Load("VIX",await kite.ResolveVix(ct)):[];if(spot.Length==0||q.Mode=="Theoretical"&&vix.Length==0)throw new InvalidOperationException("No usable historical candles returned.");lock(gate)detail="Replaying completed candles";var result=HistoricalReplay.Run(q,spot,vix,ct);await File.WriteAllTextAsync(Path.Combine(Root,"last-report.json.tmp"),JsonSerializer.Serialize(result,Json),ct);File.Move(Path.Combine(Root,"last-report.json.tmp"),Path.Combine(Root,"last-report.json"),true);lock(gate){report=result;status="Completed";detail="Replay finished. Review coverage and assumptions.";}
    }catch(OperationCanceledException){lock(gate){status="Cancelled";detail="Completed chunks retained.";}}catch(InvalidOperationException e){lock(gate){status="Failed";detail=e.Message;}}catch(Exception){lock(gate){status="Failed";detail="Historical request or local storage failed. Check session, network and disk.";}}}
    public object Sample(){var path=Path.GetFullPath(Path.Combine(env.ContentRootPath,"..","research","results_v71_sample","trades.csv"));return new{notice="Previously executed reduced Python sample replay only; not the selected date range or full C# strategy.",csv=File.Exists(path)?File.ReadAllText(path):"Sample report not found."};}
}
