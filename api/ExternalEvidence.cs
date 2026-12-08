using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

// Read-only external evidence. No broker orders, no synthetic values, no access-control bypass.
sealed record CashFlow(DateOnly Day,double Fii,double Dii,DateTimeOffset RetrievedAt);
sealed class ExternalEvidence(SentimentService sentiment,IConfiguration config,IWebHostEnvironment env,ILogger<ExternalEvidence> log):BackgroundService
{
    const string CashUrl="https://www.nseindia.com/api/fiidiiTradeReact";
    const string MasterUrl="https://assets.upstox.com/market-quote/instruments/exchange/global.json.gz";
    static readonly string[] GlobalKeys=["gift","dow","nasdaq","sp500","nikkei","hangseng","usfutures"];
    static readonly string[] FlowKeys=["fii","dii","fiveDay","futuresNet","futuresChange"];
    static readonly Dictionary<string,string[]> Names=new(){["gift"]=["GIFT NIFTY"],["dow"]=["DOW JONES","^DJI"],["nasdaq"]=["NASDAQ COMPOSITE","^IXIC"],["sp500"]=["S&P","S&P 500","^GSPC"],["nikkei"]=["NIKKEI 225","^N225"],["hangseng"]=["HANG SENG","^HSI"],["usfutures"]=["S&P 500 FUTURES","E-MINI S&P 500 FUTURES"]};
    readonly HttpClient http=new(new HttpClientHandler{AutomaticDecompression=DecompressionMethods.All,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(15)};
    readonly string cashPath=Path.Combine(env.ContentRootPath,"data","external-cash-history.json");
    Dictionary<string,string>? master; DateTimeOffset masterAt;
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    protected override async Task ExecuteAsync(CancellationToken ct){
        var nextFlows=DateTimeOffset.MinValue;
        while(!ct.IsCancellationRequested){
            var now=DateTimeOffset.UtcNow;
            // Run both independently; neither blocks the trading worker.
            var global=Guard(GlobalKeys,()=>Global(ct),ct);
            Task flows=Task.CompletedTask;
            if(now>=nextFlows){nextFlows=now.AddMinutes(30);flows=Task.WhenAll(Guard(FlowKeys[..3],()=>Cash(ct),ct),Guard(FlowKeys[3..],()=>Positions(ct),ct));}
            await Task.WhenAll(global,flows);
            await Task.Delay(TimeSpan.FromMinutes(5),ct);
        }
    }
    async Task Guard(string[] keys,Func<Task> work,CancellationToken ct){try{await work();}catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}catch(Exception e){var reason=e is HttpRequestException h&&h.StatusCode.HasValue?$"HTTP {(int)h.StatusCode.Value}; provider unavailable":e is InvalidDataException?"Provider returned an unexpected or incomplete report":e is OperationCanceledException?"Provider timed out":"Provider or local cache unavailable";sentiment.Status(keys,reason);log.LogWarning("External evidence {Keys}: {Reason}",string.Join(",",keys),reason);}}
    async Task<byte[]> Get(string url,CancellationToken ct,string? token=null){using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(15));ct=deadline.Token;using var req=new HttpRequestMessage(HttpMethod.Get,url);req.Headers.UserAgent.ParseAdd("AlgoTrader-PrivateResearch/7.3.2");req.Headers.Accept.ParseAdd("*/*");if(token!=null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);using var res=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);res.EnsureSuccessStatusCode();if(res.Content.Headers.ContentLength>8_000_000)throw new InvalidDataException();using var stream=await res.Content.ReadAsStreamAsync(ct);using var ms=new MemoryStream();byte[] buf=new byte[8192];int n;while((n=await stream.ReadAsync(buf.AsMemory(),ct))>0){if(ms.Length+n>8_000_000)throw new InvalidDataException();ms.Write(buf,0,n);}return ms.ToArray();}
    static string Str(JsonElement x,string key)=>x.TryGetProperty(key,out var v)?v.ValueKind==JsonValueKind.String?v.GetString()??"":v.ToString():"";
    static bool Num(string x,out double n)=>double.TryParse(x,NumberStyles.Float|NumberStyles.AllowThousands,Inv,out n)&&double.IsFinite(n);
    static DateOnly Day(DateTimeOffset now)=>DateOnly.FromDateTime(Technical.Ist(now).Date);
    static DateOnly Prior(DateOnly d){do{d=d.AddDays(-1);}while(d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);return d;}
    async Task Global(CancellationToken ct){
        var token=config["ExternalEvidence:UpstoxAnalyticsToken"];
        if(string.IsNullOrWhiteSpace(token)){sentiment.Status(GlobalKeys,"Not configured: read-only Upstox Analytics Token required");return;}
        if(master==null||DateTimeOffset.UtcNow-masterAt>TimeSpan.FromHours(24)){
            var bytes=await Get(MasterUrl,ct);using var raw=new MemoryStream(bytes);using Stream stream=bytes.Length>2&&bytes[0]==31&&bytes[1]==139?new GZipStream(raw,CompressionMode.Decompress):raw;using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
            if(doc.RootElement.ValueKind!=JsonValueKind.Array)throw new InvalidDataException();
            var all=doc.RootElement.EnumerateArray().Select(x=>(Name:Str(x,"name"),Key:Str(x,"instrument_key"),Symbol:Str(x,"trading_symbol"))).Where(x=>x.Key.StartsWith("GLOBAL_INDEX|",StringComparison.Ordinal)).ToArray();
            Dictionary<string,string> result=new();foreach(var key in GlobalKeys){var matches=all.Where(x=>Names[key].Contains(x.Name,StringComparer.OrdinalIgnoreCase)||Names[key].Contains(x.Symbol,StringComparer.OrdinalIgnoreCase)).Select(x=>x.Key).Distinct().ToArray();if(matches.Length==1)result[key]=matches[0];}
            master=result;masterAt=DateTimeOffset.UtcNow;
        }
        foreach(var key in GlobalKeys){
            if(!master.TryGetValue(key,out var instrument)){sentiment.Status([key],"Exact benchmark not found in provider master; no proxy substituted");continue;}
            // Individual calls isolate unsupported instrument failures. Actual last-trade timestamp, not fetch time.
            await Guard([key],async()=>{var url="https://api.upstox.com/v2/market-quote/quotes?instrument_key="+Uri.EscapeDataString(instrument);using var doc=JsonDocument.Parse(await Get(url,ct,token));var root=doc.RootElement;if(Str(root,"status")!="success"||!root.TryGetProperty("data",out var data)||data.ValueKind!=JsonValueKind.Object)throw new InvalidDataException();var q=data.EnumerateObject().Select(p=>p.Value).SingleOrDefault(x=>Str(x,"instrument_token")==instrument);var now=DateTimeOffset.UtcNow;var cue=ParseQuote(key,instrument,q,now);if(cue==null){sentiment.Status([key],"No valid price, previous-close change or last-trade timestamp");return;}sentiment.Publish(cue,now);},ct);
        }
    }
    internal static CueInput? ParseQuote(string key,string instrument,JsonElement q,DateTimeOffset now){if(q.ValueKind!=JsonValueKind.Object||!Num(Str(q,"last_price"),out var price)||!Num(Str(q,"net_change"),out var change)||price<=0||price-change<=0||!long.TryParse(Str(q,"last_trade_time"),out var ms)||ms<=0)return null;DateTimeOffset observed;try{observed=DateTimeOffset.FromUnixTimeMilliseconds(ms);}catch(ArgumentOutOfRangeException){return null;}if(observed>now||now-observed>TimeSpan.FromDays(4))return null;return new(key,100*change/(price-change),observed,"Upstox: "+instrument+" (provider timestamp; may be delayed)");}
    internal static CashFlow[] ParseCash(JsonElement root,DateTimeOffset now){if(root.ValueKind!=JsonValueKind.Array)throw new InvalidDataException();var rows=new List<(DateOnly Date,string Category,double Net)>();foreach(var r in root.EnumerateArray()){if(!DateOnly.TryParseExact(Str(r,"date"),["dd-MMM-yyyy","d-MMM-yyyy"],Inv,DateTimeStyles.None,out var d)||!Num(Str(r,"netValue"),out var net))continue;var cat=Str(r,"category").Trim().ToUpperInvariant();if(cat is "FII/FPI" or "FII" or "DII")rows.Add((d,cat=="DII"?"DII":"FII",net));}return rows.GroupBy(x=>x.Date).Where(g=>g.Count()==2&&g.Count(x=>x.Category=="FII")==1&&g.Count(x=>x.Category=="DII")==1&&g.Key<=Day(now)&&Technical.Ist(now)>=new DateTimeOffset(g.Key.ToDateTime(new TimeOnly(15,30)),Technical.Offset)).Select(g=>new CashFlow(g.Key,g.Single(x=>x.Category=="FII").Net,g.Single(x=>x.Category=="DII").Net,now)).ToArray();}
    async Task Cash(CancellationToken ct){
        using var doc=JsonDocument.Parse(await Get(CashUrl,ct));var now=DateTimeOffset.UtcNow;var parsed=ParseCash(doc.RootElement,now);if(parsed.Length==0)throw new InvalidDataException();
        CashFlow[] old=File.Exists(cashPath)?JsonSerializer.Deserialize<CashFlow[]>(await File.ReadAllTextAsync(cashPath,ct))??[]:[];
        var history=old.Concat(parsed).GroupBy(x=>x.Day).Select(g=>g.Last()).Where(x=>x.Day>=Day(now).AddDays(-40)).OrderByDescending(x=>x.Day).ToArray();Directory.CreateDirectory(Path.GetDirectoryName(cashPath)!);await File.WriteAllTextAsync(cashPath+".tmp",JsonSerializer.Serialize(history),ct);File.Move(cashPath+".tmp",cashPath,true);
        var expected=Prior(Day(now));var last=history.FirstOrDefault(x=>x.Day==expected);if(last==null){sentiment.Status(FlowKeys[..3],"Prior weekday report unavailable (holiday or report missing)");return;}
        const string source="NSE provisional cash activity (NSE/BSE/MSEI); observation = retrieval time";
        sentiment.Publish(new("fii",last.Fii,last.RetrievedAt,source,last.Day),now);sentiment.Publish(new("dii",last.Dii,last.RetrievedAt,source,last.Day),now);
        var days=new List<DateOnly>();for(var d=expected;days.Count<5;d=Prior(d))days.Add(d);var five=history.Where(x=>days.Contains(x.Day)).ToArray();if(five.Length==5)sentiment.Publish(new("fiveDay",five.Sum(x=>x.Fii+x.Dii),last.RetrievedAt,source+"; five verified weekday reports",last.Day),now);else sentiment.Status(["fiveDay"],$"Collecting cash history: {five.Length}/5 prior weekdays; holidays/gaps excluded from score");
    }
    static string ParticipantUrl(DateOnly d)=>"https://archives.nseindia.com/content/nsccl/fao_participant_oi_"+d.ToString("ddMMyyyy",Inv)+".csv";
    internal static double ParsePosition(string csv,DateOnly day){using var parser=new TextFieldParser(new StringReader(csv));parser.SetDelimiters(",");parser.HasFieldsEnclosedInQuotes=true;var title=parser.ReadFields()??[];if(!string.Join(", ",title.Select(field=>field.Trim())).Contains(day.ToString("MMM d, yyyy",Inv),StringComparison.OrdinalIgnoreCase)&&!string.Join(", ",title.Select(field=>field.Trim())).Contains(day.ToString("MMM dd, yyyy",Inv),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();var head=parser.ReadFields()??[];int l=Array.FindIndex(head,s=>s.Trim().Equals("Future Index Long",StringComparison.OrdinalIgnoreCase)),r=Array.FindIndex(head,s=>s.Trim().Equals("Future Index Short",StringComparison.OrdinalIgnoreCase));if(l<1||r<1)throw new InvalidDataException();while(!parser.EndOfData){var row=parser.ReadFields()??[];if(row.Length>Math.Max(l,r)&&row[0].Trim().Equals("FII",StringComparison.OrdinalIgnoreCase)&&Num(row[l],out var a)&&Num(row[r],out var b)&&a>=0&&b>=0&&a==Math.Truncate(a)&&b==Math.Truncate(b))return a-b;}throw new InvalidDataException();}
    async Task Positions(CancellationToken ct){var now=DateTimeOffset.UtcNow;var day=Prior(Day(now));var prev=Prior(day);var url=ParticipantUrl(day);var v=ParsePosition(System.Text.Encoding.UTF8.GetString(await Get(url,ct)),day);now=DateTimeOffset.UtcNow;sentiment.Publish(new("futuresNet",v,now,"NSE participant-wise OI; index futures net contracts; retrieved",day),now);await Guard(["futuresChange"],async()=>{var p=ParsePosition(System.Text.Encoding.UTF8.GetString(await Get(ParticipantUrl(prev),ct)),prev);sentiment.Publish(new("futuresChange",v-p,DateTimeOffset.UtcNow,"NSE participant-wise OI; prior weekday net change; retrieved",day),DateTimeOffset.UtcNow);},ct);}
    public static void SelfTest(){var now=new DateTimeOffset(2026,12,7,10,0,0,Technical.Offset);using var q=JsonDocument.Parse("{\"last_price\":102,\"net_change\":2,\"last_trade_time\":\""+now.AddMinutes(-2).ToUnixTimeMilliseconds()+"\"}");if(ParseQuote("gift","test",q.RootElement,now)?.Value!=2||ParseQuote("gift","test",q.RootElement,now.AddMinutes(-3))!=null)throw new Exception("Quote parser test failed");using var c=JsonDocument.Parse("[{\"category\":\"FII/FPI\",\"date\":\"04-Dec-2026\",\"netValue\":\"-100.5\"},{\"category\":\"DII\",\"date\":\"04-Dec-2026\",\"netValue\":\"200\"}]");if(ParseCash(c.RootElement,now).Single().Fii!=-100.5||ParsePosition("Participant wise Open Interest as on Dec 4, 2026\nClient Type,Future Index Long,Future Index Short\nFII,100,150\n",new DateOnly(2026,12,4))!=-50)throw new Exception("Institutional parser test failed");Console.WriteLine("External evidence parser self-tests passed.");}
}
