using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

// Only session authentication and market-data GET requests. No order APIs.
sealed class KiteReadOnly(IConfiguration config) : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All }) { BaseAddress = new Uri("https://api.kite.trade/"), Timeout = TimeSpan.FromSeconds(25) };
    private readonly SemaphoreSlim gate = new(1,1);
    private readonly Dictionary<string,(DateOnly Day,List<Contract> Items)> cache = new();
    private string? accessToken;
    private DateTimeOffset lastQuote = DateTimeOffset.MinValue;
    private DateTimeOffset lastHistory = DateTimeOffset.MinValue;
    private string Key => config["Kite:ApiKey"]?.Trim() ?? "";
    private string Secret => config["Kite:ApiSecret"]?.Trim() ?? "";
    private static DateTimeOffset IstNow => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330));
    public object Status() => new { configured=Key.Length>0 && Secret.Length>0, connected=Volatile.Read(ref accessToken)!=null, mode="READ-ONLY QUOTE SNAPSHOTS", now=IstNow };
    public object LoginLink() { RequireConfig(); return new { url="https://kite.zerodha.com/connect/login?v=3&api_key="+Uri.EscapeDataString(Key) }; }
    internal Uri StreamUri() { RequireConfig(); var token=Volatile.Read(ref accessToken)??throw new InvalidOperationException("Connect Kite first."); return new Uri("wss://ws.kite.trade?api_key="+Uri.EscapeDataString(Key)+"&access_token="+Uri.EscapeDataString(token)); }
    internal bool SameSession(Uri uri) { try{return StreamUri()==uri;}catch(InvalidOperationException){return false;} }
    private void RequireConfig() { if(Key.Length==0||Secret.Length==0) throw new InvalidOperationException("Configure Kite:ApiKey and Kite:ApiSecret in local .NET user secrets first; restart the API."); }
    public async Task<object> Connect(string requestToken,CancellationToken ct)
    {
        RequireConfig(); if(string.IsNullOrWhiteSpace(requestToken)||requestToken.Length>512)throw new InvalidOperationException("Enter the request_token from your local callback URL.");
        await gate.WaitAsync(ct);try {
            var checksum=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key+requestToken.Trim()+Secret))).ToLowerInvariant();
            using var form=new FormUrlEncodedContent(new Dictionary<string,string>{{"api_key",Key},{"request_token",requestToken.Trim()},{"checksum",checksum}});
            using var request=new HttpRequestMessage(HttpMethod.Post,"session/token"){Content=form};request.Headers.Add("X-Kite-Version","3");
            using var response=await http.SendAsync(request,ct);
            using var json=await ReadJson(response,ct);
            var token=json.RootElement.GetProperty("data").GetProperty("access_token").GetString();
            if(string.IsNullOrWhiteSpace(token))throw new InvalidOperationException("Kite did not return a session token.");
            Volatile.Write(ref accessToken,token); cache.Clear();return Status();
        }finally{gate.Release();}
    }
    public async Task<object> Disconnect(CancellationToken ct) { await gate.WaitAsync(ct); try { Volatile.Write(ref accessToken,null);cache.Clear();return Status(); }finally{gate.Release();} }
    private async Task<JsonDocument> ReadJson(HttpResponseMessage response,CancellationToken ct)
    {
        if(!response.IsSuccessStatusCode){if((int)response.StatusCode==403|| (int)response.StatusCode==401){Volatile.Write(ref accessToken,null);throw new InvalidOperationException("Kite denied access: reconnect and verify the paid data plan.");}if((int)response.StatusCode==429)throw new InvalidOperationException("Kite rate limit reached. Wait before refreshing.");throw new InvalidOperationException($"Kite request failed (HTTP {(int)response.StatusCode}). Check login, data plan and network.");}
        var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!json.RootElement.TryGetProperty("status",out var status)||status.GetString()!="success"){json.Dispose();throw new InvalidOperationException("Kite returned an unsuccessful response.");}return json;
    }
    private async Task<HttpResponseMessage> Get(string path,CancellationToken ct){var token=Volatile.Read(ref accessToken)??throw new InvalidOperationException("Connect Kite first.");using var r=new HttpRequestMessage(HttpMethod.Get,path);r.Headers.Add("X-Kite-Version","3");r.Headers.TryAddWithoutValidation("Authorization",$"token {Key}:{token}");return await http.SendAsync(r,ct);}
    private async Task<Dictionary<string,JsonElement>> Quotes(IEnumerable<string> symbols,CancellationToken ct)
    {
        var delay=TimeSpan.FromMilliseconds(1100)-(DateTimeOffset.UtcNow-lastQuote);if(delay>TimeSpan.Zero)await Task.Delay(delay,ct);
        var keys=symbols.Distinct().ToArray();if(keys.Length==0||keys.Length>100)throw new InvalidOperationException("Invalid quote batch size.");
        lastQuote=DateTimeOffset.UtcNow;using var response=await Get("quote?"+string.Join("&",keys.Select(s=>"i="+Uri.EscapeDataString(s))),ct);using var json=await ReadJson(response,ct);
        return json.RootElement.GetProperty("data").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone());
    }
    // One small batch of authenticated read-only cash quotes; preserve actual exchange/last-trade times.
    internal async Task<Dictionary<string,ParticipationQuote>> ParticipationQuotes(string[] symbols,CancellationToken ct){
        await gate.WaitAsync(ct);try{var quotes=await Quotes(symbols,ct);Dictionary<string,ParticipationQuote> result=[];
            foreach(var (key,e) in quotes){if(!symbols.Contains(key)||Num(e,"last_price") is not >0||!e.TryGetProperty("ohlc",out var o)||Num(o,"close") is not >0)continue;
                DateTimeOffset? Stamp(string name)=>DateTime.TryParseExact(Str(e,name),"yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var dt)?new DateTimeOffset(dt,Technical.Offset):null;
                var stamp=Stamp("timestamp");var trade=Stamp("last_trade_time");if(stamp==null||trade==null)continue;var at=stamp.Value<trade.Value?stamp.Value:trade.Value;
                result[key]=new(key,(double)Num(e,"last_price")!.Value,(double)Num(o,"close")!.Value,at);
            }return result;
        }finally{gate.Release();}
    }
    private static decimal? Num(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDecimal(out var x)?x:null;
    private static string? Str(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static JsonElement Depth(JsonElement e,string side)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty("depth",out var d)&&d.ValueKind==JsonValueKind.Object&&d.TryGetProperty(side,out var a)&&a.ValueKind==JsonValueKind.Array&&a.GetArrayLength()>0?a[0]:default;
    private static object View(string key,JsonElement e,Contract? c=null)=>new { symbol=key, expiry=c?.Expiry, strike=c?.Strike, right=c?.Type, lotSize=c?.Lot, instrumentToken=c?.Token ?? (long?)Num(e,"instrument_token"), lastPrice=Num(e,"last_price"), bid=Num(Depth(e,"buy"),"price"), ask=Num(Depth(e,"sell"),"price"), bidQty=Num(Depth(e,"buy"),"quantity"), askQty=Num(Depth(e,"sell"),"quantity"), volume=Num(e,"volume"), oi=Num(e,"oi"), timestamp=Str(e,"timestamp"), lastTradeTime=Str(e,"last_trade_time") };
    private async Task<List<Contract>> Instruments(string exchange,CancellationToken ct)
    {
        var day=DateOnly.FromDateTime(IstNow.Date);if(cache.TryGetValue(exchange,out var hit)&&hit.Day==day)return hit.Items;
        using var response=await Get("instruments/"+exchange,ct);
        if(!response.IsSuccessStatusCode){using var error=await ReadJson(response,ct);throw new InvalidOperationException("Instrument request failed.");}
        using var reader=new StringReader(await response.Content.ReadAsStringAsync(ct));using var parser=new TextFieldParser(reader);parser.SetDelimiters(",");parser.HasFieldsEnclosedInQuotes=true;
        var header=parser.ReadFields()??throw new InvalidOperationException("Missing instrument header.");var ix=header.Select((h,i)=>(h:h.TrimStart('\uFEFF'),i)).ToDictionary(x=>x.h,x=>x.i);
        foreach(var field in new[]{"name","tradingsymbol","expiry","strike","lot_size","instrument_type","instrument_token"})if(!ix.ContainsKey(field))throw new InvalidOperationException("Unexpected instrument file format.");
        List<Contract> result=[];while(!parser.EndOfData){ct.ThrowIfCancellationRequested();var f=parser.ReadFields();if(f==null||f.Length!=header.Length)continue;string F(string n)=>f[ix[n]];if(F("name") is not ("NIFTY" or "SENSEX"))continue;if(F("instrument_type") is not ("CE" or "PE" or "FUT"))continue;if(!DateOnly.TryParseExact(F("expiry"),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var exp)||!decimal.TryParse(F("strike"),NumberStyles.Number,CultureInfo.InvariantCulture,out var strike)||!int.TryParse(F("lot_size"),out var lot)||!long.TryParse(F("instrument_token"),out var token))continue;result.Add(new(F("name"),exchange+":"+F("tradingsymbol"),exp,strike,F("instrument_type"),lot,token));}
        cache[exchange]=(day,result);return result;
    }
    public async Task<object> Snapshot(string index,DateOnly? expiry,CancellationToken ct,int strikeCount=21)
    {
        if(index is not ("NIFTY" or "SENSEX"))throw new InvalidOperationException("Choose NIFTY or SENSEX.");if(strikeCount is <1 or >41)throw new ArgumentOutOfRangeException(nameof(strikeCount));await gate.WaitAsync(ct);try{
            var day=DateOnly.FromDateTime(IstNow.Date);var exchange=index=="NIFTY"?"NFO":"BFO";var spot=index=="NIFTY"?"NSE:NIFTY 50":"BSE:SENSEX";var items=(await Instruments(exchange,ct)).Where(c=>c.Index==index).ToList();
            var expiries=items.Where(c=>c.Type!="FUT"&&c.Expiry>=day).Select(c=>c.Expiry).Distinct().Order().ToArray();
            if(expiries.Length==0)throw new InvalidOperationException("No active options found for the selected index.");
            var selected=expiry??expiries.FirstOrDefault(x=>x>day);if(!expiries.Contains(selected))throw new InvalidOperationException("Choose an available contract expiry.");
            var future=items.Where(c=>c.Type=="FUT"&&c.Expiry>=day).OrderBy(c=>c.Expiry).FirstOrDefault();
            var q1=await Quotes(new[]{spot,"NSE:INDIA VIX"}.Concat(future==null?Array.Empty<string>():new[]{future.Symbol}),ct);
            var price=Num(q1.GetValueOrDefault(spot),"last_price");if(price==null||price<=0)throw new InvalidOperationException("Underlying quote missing. Do not use stale data.");
            var options=items.Where(c=>c.Type!="FUT"&&c.Expiry==selected).ToList();var strikes=options.Select(c=>c.Strike).Distinct().OrderBy(k=>Math.Abs(k-price.Value)).Take(strikeCount).ToHashSet();
            var chosen=options.Where(c=>strikes.Contains(c.Strike)).OrderBy(c=>c.Strike).ThenBy(c=>c.Type).ToArray();
            var q2=await Quotes(chosen.Select(c=>c.Symbol),ct);var now=IstNow;
            return new { index, expiry=selected, expiries, indexExpiryToday=expiries.Contains(day), receivedAt=now, marketHours=now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)&&now.TimeOfDay>=TimeSpan.FromHours(9.25)&&now.TimeOfDay<TimeSpan.FromHours(15.5), spot=View(spot,q1.GetValueOrDefault(spot)), vix=View("NSE:INDIA VIX",q1.GetValueOrDefault("NSE:INDIA VIX")), future=future==null?null:View(future.Symbol,q1.GetValueOrDefault(future.Symbol),future), options=chosen.Select(c=>View(c.Symbol,q2.GetValueOrDefault(c.Symbol),c)).ToArray(), notice="On-demand snapshots, not synchronized ticks or executable fills. Check exchange timestamps, depth and holidays. No automatic trading or mark updates." };
        }finally{gate.Release();}
    }
    internal async Task<(long Token,string Symbol)> ResolveHistory(string index,bool future,CancellationToken ct)
    {
        if(index is not ("NIFTY" or "SENSEX"))throw new InvalidOperationException("Choose NIFTY or SENSEX.");
        await gate.WaitAsync(ct);try{
            if(future){var items=await Instruments(index=="NIFTY"?"NFO":"BFO",ct);var day=DateOnly.FromDateTime(IstNow.Date);var f=items.Where(x=>x.Index==index&&x.Type=="FUT"&&x.Expiry>=day).OrderBy(x=>x.Expiry).FirstOrDefault()??throw new InvalidOperationException("No current futures contract.");return(f.Token,f.Symbol);}
            var symbol=index=="NIFTY"?"NSE:NIFTY 50":"BSE:SENSEX";var q=await Quotes(new[]{symbol},ct);var token=Num(q.GetValueOrDefault(symbol),"instrument_token");if(token is null or <=0)throw new InvalidOperationException("Index token unavailable.");return((long)token.Value,symbol);
        }finally{gate.Release();}
    }
    internal async Task<long> ResolveVix(CancellationToken ct){await gate.WaitAsync(ct);try{var q=await Quotes(new[]{"NSE:INDIA VIX"},ct);var token=Num(q.GetValueOrDefault("NSE:INDIA VIX"),"instrument_token");if(token is null or <=0)throw new InvalidOperationException("VIX token unavailable.");return (long)token.Value;}finally{gate.Release();}}
    internal async Task<Candle[]> MinuteHistory(long token,DateTimeOffset from,DateTimeOffset to,CancellationToken ct)
    {
        await gate.WaitAsync(ct);try{
            var delay=TimeSpan.FromMilliseconds(550)-(DateTimeOffset.UtcNow-lastHistory);if(delay>TimeSpan.Zero)await Task.Delay(delay,ct);lastHistory=DateTimeOffset.UtcNow;
            string F(DateTimeOffset d)=>Uri.EscapeDataString(d.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture));
            if(from>=to)throw new InvalidOperationException("Historical candle range invalid: start must precede end.");
            using var response=await Get($"instruments/historical/{token}/minute?from={F(from)}&to={F(to)}&continuous=0&oi=0",ct);
            if((int)response.StatusCode==400)throw new InvalidOperationException($"Kite historical request rejected (HTTP 400); instrument token {token}, from {from:yyyy-MM-dd HH:mm:ss zzz}, to {to:yyyy-MM-dd HH:mm:ss zzz}. Check instrument and range.");
            using var json=await ReadJson(response,ct);
            return json.RootElement.GetProperty("data").GetProperty("candles").EnumerateArray().Select(x=>new Candle(DateTimeOffset.Parse(x[0].GetString()!,CultureInfo.InvariantCulture),x[1].GetDouble(),x[2].GetDouble(),x[3].GetDouble(),x[4].GetDouble(),x[5].GetInt64())).ToArray();
        }finally{gate.Release();}
    }
    internal async Task<OiHistoryPoint?> PreviousOi(long token,DateOnly day,CancellationToken ct){
        await gate.WaitAsync(ct);try{
            var delay=TimeSpan.FromMilliseconds(550)-(DateTimeOffset.UtcNow-lastHistory);if(delay>TimeSpan.Zero)await Task.Delay(delay,ct);lastHistory=DateTimeOffset.UtcNow;
            var from=day.AddDays(-14).ToString("yyyy-MM-dd")+" 09:15:00";var to=day.AddDays(-1).ToString("yyyy-MM-dd")+" 15:30:00";
            using var response=await Get($"instruments/historical/{token}/day?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}&continuous=0&oi=1",ct);using var doc=await ReadJson(response,ct);
            return doc.RootElement.GetProperty("data").GetProperty("candles").EnumerateArray().Where(x=>x.GetArrayLength()>=7&&x[6].ValueKind==JsonValueKind.Number&&x[6].GetInt64()>0).Select(x=>new OiHistoryPoint(DateOnly.FromDateTime(Technical.Ist(DateTimeOffset.Parse(x[0].GetString()!,CultureInfo.InvariantCulture)).Date),x[4].GetDecimal(),x[6].GetInt64())).Where(x=>x.Date<day).OrderBy(x=>x.Date).LastOrDefault();
        }finally{gate.Release();}}
    // POST to the calculation-only margin endpoint, never the order endpoint.
    internal async Task<decimal> BasketMargin(ResearchLeg[] legs,CancellationToken ct,int lots=1){
        await gate.WaitAsync(ct);try{
            var token=Volatile.Read(ref accessToken)??throw new InvalidOperationException("Connect Kite first.");
            var payload=legs.OrderBy(l=>l.Side=="BUY"?0:1).Select(l=>new{exchange=l.Symbol.Split(':')[0],tradingsymbol=l.Symbol.Split(':')[1],transaction_type=l.Side,variety="regular",product="NRML",order_type="LIMIT",quantity=checked(l.LotSize*lots),price=l.Side=="BUY"?l.Ask:l.Bid,trigger_price=0}).ToArray();
            using var req=new HttpRequestMessage(HttpMethod.Post,"margins/basket?consider_positions=false");req.Headers.Add("X-Kite-Version","3");req.Headers.TryAddWithoutValidation("Authorization",$"token {Key}:{token}");req.Content=new StringContent(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");
            using var response=await http.SendAsync(req,ct);using var doc=await ReadJson(response,ct);var d=doc.RootElement.GetProperty("data");decimal a=d.GetProperty("initial").GetProperty("total").GetDecimal(),b=d.GetProperty("final").GetProperty("total").GetDecimal();if(a<=0||b<=0)throw new InvalidOperationException("Basket margin missing or invalid.");return Math.Max(a,b);
        }finally{gate.Release();}}
    public void Dispose(){http.Dispose();gate.Dispose();}
    private sealed record Contract(string Index,string Symbol,DateOnly Expiry,decimal Strike,string Type,int Lot,long Token);
}
record KiteToken(string RequestToken);
