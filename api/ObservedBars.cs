// Observed OHLC from sampled index quotes, not exchange-complete candles. No volume inferred.
sealed class ObservedBars
{
    readonly object gate=new(); readonly Dictionary<(string Symbol,DateTimeOffset Start),Candle> bars=new(); readonly Dictionary<string,DateTimeOffset> last=new();
    public void Clear(){lock(gate){bars.Clear();last.Clear();}}
    public void Add(string symbol,MarketTick t){if(t.ExchangeTime is not {} exchange||t.Ltp<=0||!Technical.InSession(exchange)||(t.ReceivedAt-exchange).TotalSeconds is < -2 or > 5)return;lock(gate){if(last.TryGetValue(symbol,out var previous)&&exchange<previous)return;last[symbol]=exchange;var start=Technical.Bucket(exchange,1);double x=(double)t.Ltp;var key=(symbol,start);bars[key]=bars.TryGetValue(key,out var c)?c with{High=Math.Max(c.High,x),Low=Math.Min(c.Low,x),Close=x}:new(start,x,x,x,x,0);foreach(var k in bars.Keys.Where(k=>k.Start<start.AddHours(-8)).ToArray())bars.Remove(k);}}
    public object Read(){lock(gate){return new{notice="Sampled index OHLC since stream connection; may be incomplete even after minute ends. Reset on reconnect. Not used in indicators.",symbols=bars.GroupBy(x=>x.Key.Symbol).Select(g=>new{symbol=g.Key,lastTick=last[g.Key],frames=new[]{1,5,15,30}.Select(n=>new{minutes=n,bars=g.Select(x=>x.Value).GroupBy(x=>Technical.Bucket(x.Start,n)).OrderBy(x=>x.Key).TakeLast(5).Select(b=>{var a=b.OrderBy(x=>x.Start).ToArray();return new{start=b.Key,open=a[0].Open,high=a.Max(x=>x.High),low=a.Min(x=>x.Low),close=a[^1].Close,observedMinutes=a.Length};}).ToArray()}).ToArray()}).ToArray()};}}
}
