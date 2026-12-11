// Deterministic paper scan with synthetic candles and a liquid, model-priced option chain.
static class NeutralEntrySelfTest
{
    public static void Run()
    {
        var now = new DateTimeOffset(2026, 12, 9, 11, 0, 5, Technical.Offset);
        var end = now.AddSeconds(-5);
        var expiry = DateOnly.FromDateTime(now.Date.AddDays(2));
        const double spot = 26000, atr = 25;
        var bars = Enumerable.Range(0, 21).Select(i =>
        {
            double width = i % 3 == 1 ? atr : atr / 2;
            return new Candle(end.AddMinutes(5 * (i - 21)), spot, spot + width, spot - width, spot, 100);
        }).ToArray();
        var frame = new IndicatorView(5, bars.Length, bars[^1].Start, spot, spot, spot, 50, atr, 16,
            spot, spot + 2 * atr, spot - 2 * atr, bars);
        var snapshot = new TechnicalSnapshot("NIFTY", now, "spot", "future", "2026-12-09", end, true,
            105, 105, true, spot + 2 * atr, spot - 2 * atr, spot - 1, end,
            [frame, frame with { Minutes = 15 }, frame with { Minutes = 30 }], "", bars);
        var quotes = new List<FeedQuote>();
        void Quote(string symbol, decimal price, string? right = null, int? strike = null)
        {
            long token = quotes.Count + 1;
            var contract = new WatchContract(token, symbol, "NIFTY", right == null ? null : expiry.ToString("yyyy-MM-dd"),
                right, strike, 65);
            decimal bid = price - .025m, ask = price + .025m;
            var tick = new MarketTick(token, price, 10000, 10000, bid, ask, 6500, 6500, now, now,
                [new(bid, 6500)], [new(ask, 6500)]);
            quotes.Add(new(contract, tick, true));
        }
        Quote("spot", (decimal)spot);
        Quote("future", (decimal)spot);
        Quote("NSE:INDIA VIX", 15);
        double years = (new DateTimeOffset(expiry.ToDateTime(new TimeOnly(15, 30)), Technical.Offset) - now).TotalDays / 365;
        for (int strike = 25200; strike <= 26800; strike += 50)
        {
            foreach (var right in new[] { "CE", "PE" })
                Quote($"{strike}{right}", (decimal)Quant.Price(spot, strike, years, .15, right == "CE"), right, strike);
        }
        var feed = new FeedView(now, true, DateOnly.FromDateTime(now.Date), [], quotes.ToArray());
        DirectionalEntrySelfTest.Run(snapshot, feed);
        var analysis = Quant.Analyse("NIFTY", snapshot, feed);
        var condor = analysis.Candidates.FirstOrDefault(c => c.Strategy == "IronCondor" && c.Confidence == 74);
        if (condor == null || !analysis.Scores.Single(s => s.Bias == "Neutral").Confirmed)
            throw new Exception("Balanced range should produce a first-bar condor. " + analysis.Note);
        if (Quant.Analyse("NIFTY", snapshot, feed, revalidate: condor).Candidates.Length != 1)
            throw new Exception("Balanced-range condor failed exact spread revalidation.");
        if (analysis.Candidates.SelectMany(c => c.Legs).Any(l => l.Side == "SELL" && Math.Abs(l.Model.Delta) > .15))
            throw new Exception("A passing original band must retain priority.");

        // Make the original shorts unavailable, retaining the surrounding hedge strikes.
        bool InOriginalBand(FeedQuote q)
        {
            if (q.Contract.Strike is not {} strike) return false;
            var model = Quant.Fit(spot, (double)strike, years, (double)q.Tick!.Ltp, q.Contract.Right == "CE");
            return model != null && Math.Abs(model.Delta) is >= .10 and <= .15;
        }
        var sparse = feed with { Quotes = quotes.Where(q => !InOriginalBand(q)).ToArray() };
        var expanded = Quant.Analyse("NIFTY", snapshot, sparse);
        var alternative = expanded.Candidates.FirstOrDefault();
        if (alternative == null || alternative.Strategy != "IronCondor" || alternative.Confidence != condor.Confidence)
            throw new Exception("Expected a wider-band condor at the original sizing tier. " + expanded.Note);
        var shortDeltas = alternative.Legs.Where(l => l.Side == "SELL").Select(l => Math.Abs(l.Model.Delta)).ToArray();
        if (shortDeltas.Any(d => d < .10 || d > .20) || !shortDeltas.Any(d => d > .15)
            || alternative.StressLoss == null || alternative.ScenarioProfit < .05m * alternative.StressLoss)
            throw new Exception("Extended condor must satisfy delta and scenario limits.");
        if (Quant.Analyse("NIFTY", snapshot, feed, revalidate: alternative).Candidates.Length != 1)
            throw new Exception("Wider condor should revalidate when original-band liquidity returns.");
        // Earlier trading lifts session VWAP by 2.08 ATR; recent prices have settled below it.
        var displacedBars = bars.Select((b, i) => i < 8
            ? b with { Open=b.Open+136.5, High=b.High+136.5, Low=b.Low+136.5, Close=b.Close+136.5 }
            : i >= bars.Length-3 ? b with { High=spot+5, Low=spot-5 } : b).ToArray();
        var displaced = snapshot with { FutureVwap=spot+2.08*atr, FutureFive=displacedBars, TimeMatchedRvol=.42 };
        var breadth = new ParticipationReport(24,24,24,7,7,10,6,1,1,8,15,now,"Synthetic");
        var sentiment = new SentimentService();
        sentiment.Publish(new("gift",0,now,"Synthetic"),now);
        var cues = sentiment.Capture(now);
        var local = Quant.Analyse("NIFTY", displaced, feed, cues:cues, participation:breadth);
        var rangeSignal = local.Scores.Single(s => s.Bias == "Neutral");
        var localCondor = local.Candidates.FirstOrDefault();
        if (!rangeSignal.LocalRangeBalanced || rangeSignal.DirectionScore >= 90 || localCondor?.Strategy != "IronCondor"
            || localCondor.Confidence != 74)
            throw new Exception("Three-bar local range should reach first-bar spread selection. " + local.Note);
        if (Quant.Analyse("NIFTY", displaced, feed, cues:cues, participation:breadth, revalidate:localCondor).Candidates.Length != 1)
            throw new Exception("Local range condor should pass exact spread revalidation.");
        var escaped = feed with { Quotes=quotes.Select(q => q.Contract.Symbol=="future"
            ? q with { Tick=q.Tick! with { Ltp=(decimal)spot+9 } } : q).ToArray() };
        if (Quant.Analyse("NIFTY", displaced, escaped, cues:cues, participation:breadth, revalidate:localCondor).Candidates.Length != 0)
            throw new Exception("Quote outside the local range must invalidate the offered condor.");
        // The chain is executable at one lot. A second lot has no available depth at the offer check.
        var thin = feed with { Quotes = quotes.Select(q => q with { Tick=q.Tick! with {
            Bids=[new(q.Tick!.Bid!.Value,65)], Asks=[new(q.Tick.Ask!.Value,65)] } }).ToArray() };
        var oneLot = condor with { Margin=400000 };
        var twoLots = Quant.Size(condor,2) with { Margin=800000 };
        var rejectionReasons = new List<string>();
        var fallback = ResearchPaper.SelectExecutable([twoLots], [oneLot], thin, _ => null, rejectionReasons);
        if (fallback?.Lots != 1 || !Quant.SameSpread(oneLot,fallback) || rejectionReasons.Count != 1)
            throw new Exception("A checked one-lot spread must survive loss of larger depth. " + string.Join(", ",rejectionReasons));
        if (ResearchPaper.SelectExecutable([twoLots], [oneLot], feed, _ => null, [])?.Lots != 2)
            throw new Exception("A larger executable basket keeps its priority.");
        if (ResearchPaper.SelectExecutable([twoLots,oneLot], [], thin, _ => null, [])?.Lots != 1)
            throw new Exception("A rejected first choice cannot hide an executable ranked alternative.");
        if (ResearchPaper.SelectExecutable([twoLots], [oneLot], thin, _ => "Daily stop", []) != null)
            throw new Exception("One-lot fallback must respect the current risk gate.");
        var blocked = Quant.Analyse("NIFTY", snapshot, feed with { Expiring = ["NIFTY"] });
        if (blocked.Candidates.Length != 0) throw new Exception("Expiry veto must apply to the balanced range.");
        Console.WriteLine("Synthetic neutral scan and spread revalidation passed.");
    }
}
