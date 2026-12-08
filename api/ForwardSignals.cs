using System.Text.Json;

record ForwardCall(string Index, DateTimeOffset Bar, DateTimeOffset Issued, DateTimeOffset Start,
    double Atr, string Price, string Vwap, string Breadth, string Evidence, string? Outcome = null);

sealed class ForwardSignals(TechnicalService technical, KiteStream feed, ParticipationService participation,
    IWebHostEnvironment env, ILogger<ForwardSignals> log) : BackgroundService
{
    readonly string path = Path.Combine(env.ContentRootPath, "data", "forward-signals-v1.json");
    readonly object gate = new();
    List<ForwardCall>? journal;
    string status = "Waiting for market data";

    List<ForwardCall> Rows => journal ??= File.Exists(path)
        ? JsonSerializer.Deserialize<List<ForwardCall>>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid forward journal")
        : [];

    internal static string Outcome(ForwardCall call, Candle[] bars)
    {
        if (bars.Length != 6 || bars.Where((b, i) => b.Start != call.Start.AddMinutes(i * 5)).Any())
            return "Missing";
        double upper = bars[0].Open + call.Atr, lower = bars[0].Open - call.Atr;
        if (bars[^1].Close > upper) return "Bullish";
        if (bars[^1].Close < lower) return "Bearish";
        return bars.All(b => b.High <= upper && b.Low >= lower) ? "Neutral" : "Mixed";
    }

    internal static ForwardCall? Predict(TechnicalSnapshot h, ParticipationReport breadth, DateTimeOffset now)
    {
        var five = h.Frames.Single(x => x.Minutes == 5);
        var fifteen = h.Frames.Single(x => x.Minutes == 15);
        if (!h.Fresh || five.LastStart is not {} bar || five.Atr14 is not > 0 ||
            five.Close is not {} spot || five.Recent.Length < 2 || fifteen.Recent.Length < 2 ||
            !h.OpeningRangeReady || h.OpeningHigh is not {} high || h.OpeningLow is not {} low ||
            (now - bar.AddMinutes(5)).TotalSeconds is < 0 or > 120 ||
            now.TimeOfDay < new TimeSpan(9,45,0) || now.TimeOfDay >= new TimeSpan(14,55,0))
            return null;
        var prior = fifteen.Recent[^2];
        var last = fifteen.Recent[^1];
        if (prior.Start.Date != bar.Date || prior.Start.AddMinutes(15) != last.Start ||
            last.Start.AddMinutes(15) != Technical.Bucket(bar.AddMinutes(5),15)) return null;
        string price = "Wait";
        if (last.High > prior.High && last.Low > prior.Low && spot > high) price = "Bullish";
        else if (last.High < prior.High && last.Low < prior.Low && spot < low) price = "Bearish";
        else if (last.High <= prior.High && last.Low >= prior.Low && spot >= low && spot <= high && five.Adx14 < 20) price = "Neutral";

        var future = h.FutureFive.LastOrDefault();
        double? distance = future?.Start == bar && h.FutureVwap is {} vw &&
            h.FutureLastEnd is {} end && (now-end).TotalSeconds is >=0 and <=120
            ? (future.Close-vw)/five.Atr14.Value : null;
        bool supportsVwap = price switch {
            "Bullish" => distance > 0, "Bearish" => distance < 0,
            "Neutral" => distance.HasValue && Math.Abs(distance.Value) <= .5, _ => false };
        bool supportsBreadth = breadth.Ready && (price switch {
            "Bullish" => breadth.UpFraction >= .55 && breadth.UpSectors >= 3,
            "Bearish" => breadth.DownFraction >= .55 && breadth.DownSectors >= 3,
            "Neutral" => Math.Max(breadth.UpFraction,breadth.DownFraction) < .55, _ => false });
        string evidence = $"15m H/L {prior.High:F1}/{prior.Low:F1} → {last.High:F1}/{last.Low:F1}. Spot {spot:F1}, opening range {low:F1}–{high:F1}. Futures distance from VWAP in ATR: {distance?.ToString("F2") ?? "missing"}. Breadth: {breadth.Matched}/{breadth.Expected} matched, {breadth.Up} up, {breadth.Down} down, sectors up/down {breadth.UpSectors}/{breadth.DownSectors}.";
        return new(h.Index, bar, now, bar.AddMinutes(10), five.Atr14.Value, price,
            supportsVwap ? price : "Wait", supportsVwap && supportsBreadth ? price : "Wait", evidence);
    }

    void Observe(TechnicalSnapshot h, ParticipationReport breadth, DateTimeOffset now)
    {
        var bars = h.Frames.Single(x => x.Minutes == 5).Recent;
        lock (gate) {
            var next = new List<ForwardCall>(Rows);
            bool changed = false;
            for (int i = 0; i < next.Count; i++) {
                var c = next[i];
                var end = c.Start.AddMinutes(30);
                if (c.Index != h.Index || c.Outcome != null || now < end) continue;
                var window = bars.Where(x => x.Start >= c.Start && x.Start < end).ToArray();
                string outcome = Outcome(c,window);
                if (outcome == "Missing" && now < end.AddMinutes(10)) continue;
                next[i] = c with { Outcome = outcome };
                changed = true;
            }
            var call = Predict(h,breadth,now);
            if (call != null && !next.Any(x => x.Index == call.Index && x.Bar == call.Bar)) {
                next.Add(call);
                changed = true;
            }
            if (!changed) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path+".tmp",JsonSerializer.Serialize(next));
            File.Move(path+".tmp",path,true);
            journal = next;
        }
    }

    public object Report(string index)
    {
        lock (gate) {
            var rows = Rows.Where(x => x.Index == index).ToArray();
            var graded = rows.Where(x => x.Outcome is not (null or "Missing")).ToArray();
            var metrics = new List<object>();
            foreach (var (label, select) in new (string, Func<ForwardCall,string>)[] {
                ("Price structure", x=>x.Price), ("With futures VWAP", x=>x.Vwap), ("With VWAP and breadth", x=>x.Breadth) }) {
                foreach (var bias in new[]{"Bullish","Bearish","Neutral"}) {
                    int called = graded.Count(x=>select(x)==bias);
                    int correct = graded.Count(x=>select(x)==bias && x.Outcome==bias);
                    metrics.Add(new {label,bias,called,correct,actual=graded.Count(x=>x.Outcome==bias)});
                }
            }
            return new {status, metrics, observations=rows.Length, pending=rows.Count(x=>x.Outcome==null),
                missing=rows.Count(x=>x.Outcome=="Missing"), recent=rows.Reverse().Take(12).ToArray()};
        }
    }

    internal static void SelfTest()
    {
        var start = new DateTimeOffset(2026,12,8,10,5,0,Technical.Offset);
        var call = new ForwardCall("NIFTY", start.AddMinutes(-10), start.AddMinutes(-4), start, 2,
            "Bullish","Wait","Wait","fixture");
        var bars = Enumerable.Range(0,6).Select(i=>new Candle(start.AddMinutes(5*i),100,101,99,100,0)).ToArray();
        void Check(bool ok) { if (!ok) throw new InvalidDataException("Forward journal regression"); }
        Check(Outcome(call,bars)=="Neutral");
        bars[0]=bars[0] with { High=103 };
        Check(Outcome(call,bars)=="Mixed");
        bars[5]=bars[5] with { High=104, Close=103 };
        Check(Outcome(call,bars)=="Bullish");
        bars[5]=bars[5] with { Low=96, Close=97 };
        Check(Outcome(call,bars)=="Bearish");
        Check(Outcome(call,bars[..5])=="Missing");
        bars[2]=bars[1];
        Check(Outcome(call,bars)=="Missing");
        var signalBar = start.AddMinutes(-5);
        var spot = new Candle(signalBar,104,108,103,107,0);
        var prior15 = spot with {Start=start.AddMinutes(-35),High=102,Low=99};
        var last15 = spot with {Start=start.AddMinutes(-20),High=108,Low=101};
        var frame = new IndicatorView(5,2,signalBar,107,null,null,null,2,24,null,null,null,[prior15,spot]);
        var slow = frame with {Minutes=15,Recent=[prior15,last15]};
        var now=start.AddSeconds(12);
        var history=new TechnicalSnapshot("NIFTY",now,"spot","future","2026-12-08",start,true,100,100,
            true,105,95,102,start,[frame,slow],"",[spot]);
        var broad=new ParticipationReport(24,24,24,18,4,2,6,4,1,18,4,now,"fixture");
        var signal=Predict(history,broad,now);
        Check(signal is {Price:"Bullish",Vwap:"Bullish",Breadth:"Bullish"} && signal.Start>now);
        Check(Predict(history with {FutureVwap=null},broad,now) is {Price:"Bullish",Vwap:"Wait",Breadth:"Wait"});
        Check(Predict(history,broad with {Matched=0},now) is {Vwap:"Bullish",Breadth:"Wait"});
        Check(Predict(history,broad,now.AddMinutes(3))==null);
        Console.WriteLine("Forward signal and outcome self-tests passed.");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
        while (await timer.WaitForNextTickAsync(ct)) {
            if (!Technical.InSession(DateTimeOffset.UtcNow) || !feed.Capture().Ready) {
                lock (gate) status = "Waiting for an open market and connected watchlists";
                continue;
            }
            foreach (var index in new[]{"NIFTY","SENSEX"}) {
                try {
                    var snapshot = await technical.Refresh(index, ct);
                    var now = Technical.Ist(DateTimeOffset.UtcNow);
                    Observe(snapshot,participation.Capture(now),now);
                    lock (gate) status = "Observing completed bars";
                } catch (Exception ex) when (!ct.IsCancellationRequested) {
                    log.LogWarning("Forward observation unavailable for {Index}: {Type}",index,ex.GetType().Name);
                    lock (gate) status = $"Observation unavailable for {index}";
                }
            }
        }
    }
}
