// Exercise the paper scan across two consecutive completed bars in both directions.
static class DirectionalEntrySelfTest
{
    public static void Run(TechnicalSnapshot template, FeedView feed)
    {
        foreach (int sign in new[] { 1, -1 })
        {
            const double spot = 26000;
            string bias = sign > 0 ? "Bullish" : "Bearish";
            var sentiment = new SentimentService();
            foreach (var cue in sentiment.Capture(feed.Now).Where(c => !c.Definition.Institutional))
                sentiment.Publish(new(cue.Definition.Key, sign, feed.Now.AddMinutes(-5), "Synthetic"), feed.Now);
            IndexAnalysis Scan(int offset, SignalScore[] prior, double relativeVolume = 1.4)
            {
                var now = feed.Now.AddMinutes(offset * 5);
                var end = template.LastCompletedEnd.AddMinutes(offset * 5);
                var bars = Enumerable.Range(0, 21).Select(i =>
                {
                    double close = spot + sign * (i - 20 + offset) * 10;
                    return new Candle(end.AddMinutes(5 * (i-21)), close-sign*8,
                        close+(sign>0?1:10), close-(sign>0?10:1), close, 100);
                }).ToArray();
                var last = bars[^1].Close;
                var frame = template.Frames[0] with { LastStart=bars[^1].Start, Close=last,
                    Ema20=last-sign*15, Ema50=last-sign*30, Rsi14=50+sign*18, Adx14=32, Recent=bars };
                var snapshot = template with { LastCompletedEnd=end, AsOf=now, FutureLastEnd=end,
                    FutureFive=bars, FutureVwap=last-sign*25, TimeMatchedRvol=relativeVolume,
                    Frames=[frame,frame with { Minutes=15 },frame with { Minutes=30 }] };
                var quotes = feed.Quotes.Select(q => q with { Tick=q.Tick! with {
                    ReceivedAt=now, ExchangeTime=now,
                    Ltp=q.Contract.Symbol is "spot" or "future" ? (decimal)last : q.Tick!.Ltp } }).ToArray();
                return Quant.Analyse("NIFTY",snapshot,feed with { Now=now, Quotes=quotes },
                    cues:sentiment.Capture(now),priorScores:prior);
            }
            var first = Scan(-1, []);
            var second = Scan(0, first.Scores);
            var signal = second.Scores.Single(s => s.Bias == bias);
            if (!signal.Confirmed || signal.ConfirmationSummary != $"{bias} setup confirmed by futures trend continuation."
                || first.Candidates.Length != 0 || !second.Candidates.Any(c => c.Strategy == (sign>0?"BullPut":"BearCall")))
                throw new Exception($"Expected {bias} continuation inside opening range. {second.Note}");
            if (Scan(0,first.Scores,.42).Scores.Single(s => s.Bias == bias).Confirmed)
                throw new Exception("Weak volume must not confirm a continuation inside the opening range.");
        }
        Console.WriteLine("Directional paper continuation scans passed.");
    }
}
