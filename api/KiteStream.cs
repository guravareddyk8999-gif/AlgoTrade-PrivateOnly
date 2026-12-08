using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

// INR instruments only (NIFTY, SENSEX, VIX, NFO/BFO derivatives).
record DepthLevel(decimal Price,long Quantity);
record MarketTick(long Token, decimal Ltp, long? Volume, long? Oi, decimal? Bid, decimal? Ask,
    long? BidQty, long? AskQty, DateTimeOffset? ExchangeTime, DateTimeOffset ReceivedAt,DepthLevel[]? Bids=null,DepthLevel[]? Asks=null);
static class KitePackets
{
    static uint U32(ReadOnlySpan<byte> p,int offset)=>BinaryPrimitives.ReadUInt32BigEndian(p.Slice(offset,4));
    static int U16(ReadOnlySpan<byte> p,int offset)=>BinaryPrimitives.ReadUInt16BigEndian(p.Slice(offset,2));
    static DateTimeOffset? Time(uint t)=>t==0?null:DateTimeOffset.FromUnixTimeSeconds(t);
    static DepthLevel[] Levels(ReadOnlySpan<byte> p,int start){var rows=new DepthLevel[5];for(int i=0;i<5;i++){int j=start+12*i;rows[i]=new(U32(p,j+4)/100m,U32(p,j));}return rows;}
    public static List<MarketTick> Parse(ReadOnlySpan<byte> bytes,DateTimeOffset received)
    {
        List<MarketTick> ticks=[];
        if(bytes.Length==1)return ticks; // broker heartbeat, not a price update
        if(bytes.Length<2)throw new InvalidDataException("Truncated frame");
        int count=U16(bytes,0),offset=2;
        for(int i=0;i<count;i++){
            if(offset+2>bytes.Length)throw new InvalidDataException("Truncated packet length");
            int size=U16(bytes,offset);offset+=2;
            if(offset+size>bytes.Length)throw new InvalidDataException("Truncated packet");
            var p=bytes.Slice(offset,size);offset+=size;
            if(size is not (8 or 28 or 32 or 44 or 184))continue;
            bool full=size==184;bool derivative=size is 44 or 184;
            ticks.Add(new(U32(p,0),U32(p,4)/100m,derivative?U32(p,16):null,full?U32(p,48):null,
                full?U32(p,68)/100m:null,full?U32(p,128)/100m:null,full?U32(p,64):null,full?U32(p,124):null,
                full?Time(U32(p,60)):size==32?Time(U32(p,28)):null,received,full?Levels(p,64):null,full?Levels(p,124):null));
        }
        if(offset!=bytes.Length)throw new InvalidDataException("Unexpected frame length");
        return ticks;
    }
    public static void SelfTest(){
        var b=new byte[2+2+184+2+32];
        void W16(int i,ushort x)=>BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(i,2),x);
        void W32(int i,uint x)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(i,4),x);
        W16(0,2);W16(2,184);W32(4,123);W32(8,10500);W32(20,500);W32(52,1000);W32(64,1780000000);W32(68,65);W32(72,10450);W32(128,130);W32(132,10550);
        W32(80,130);W32(84,10400);W32(140,65);W32(144,10600);
        W16(188,32);W32(190,456);W32(194,2570000);W32(218,1780000000);
        var result=Parse(b,DateTimeOffset.UtcNow);
        if(result.Count!=2||result[0].Token!=123||result[0].Ltp!=105||result[0].Bid!=104.5m||result[0].Ask!=105.5m||result[0].BidQty!=65||result[0].AskQty!=130||result[0].Volume!=500||result[0].Oi!=1000||result[1].Ltp!=25700||result[1].Bid!=null||result[1].ExchangeTime?.ToUnixTimeSeconds()!=1780000000)throw new Exception("Packet self-test failed");
        if(result[0].Bids?.Length!=5||result[0].Asks?.Length!=5||result[0].Bids[1]!=new DepthLevel(104m,130)||result[0].Asks[1]!=new DepthLevel(106m,65)||result[1].Bids!=null)throw new Exception("Five-level packet test failed");
        if(!BookDepth.TryFill(result[0].Bids,true,130,out var avg,out var worst)||avg!=104.25m||worst!=104m||BookDepth.TryFill(result[0].Asks,false,196,out _,out _))throw new Exception("Depth fill self-test failed");
        if(!BookDepth.TryFill(result[0].Asks,false,195,out avg,out worst)||avg!=(105.5m*130+106m*65)/195||worst!=106m)throw new Exception("Ask depth fill self-test failed");
        if(BookDepth.TryFill(null,true,65,out _,out _)||BookDepth.TryFill(result[0].Bids,true,0,out _,out _))throw new Exception("Missing/zero depth self-test failed");
        if(Parse(new byte[]{0},DateTimeOffset.UtcNow).Count!=0)throw new Exception("Heartbeat self-test failed");
        try{Parse(b.AsSpan(0,b.Length-1),DateTimeOffset.UtcNow);throw new Exception("Truncation self-test failed");}catch(InvalidDataException){}
        Console.WriteLine("Kite packet self-tests passed.");
    }
}
record WatchContract(long Token,string Symbol,string Index,string? Expiry,string? Right,decimal? Strike,int? LotSize);
sealed class KiteStream(KiteReadOnly kite):BackgroundService
{
    readonly SemaphoreSlim command=new(1,1);
    readonly object gate=new();
    readonly ConcurrentDictionary<long,MarketTick> ticks=new();
    WatchContract[] universe=[];
    DateOnly watchDay; readonly HashSet<string> expiringToday=new();
    public FeedView Capture(){lock(gate){var now=DateTimeOffset.UtcNow;var ist=Ist(now);var ready=state=="Streaming"&&Hours(ist)&&watchDay==DateOnly.FromDateTime(ist.Date);return new(now,ready,watchDay,expiringToday.ToArray(),universe.Select(c=>{ticks.TryGetValue(c.Token,out var t);bool fresh=ready&&t?.ExchangeTime is {} ex&&(now-ex).TotalSeconds is >=-2 and <=5&&(now-t.ReceivedAt).TotalSeconds is >=0 and <=5;return new FeedQuote(c,t,fresh);}).ToArray());}}
    readonly ObservedBars observed=new();
    public object LiveBars()=>observed.Read();
    CancellationTokenSource? run;
    Task? receiver;
    string state="Stopped";
    string? note;
    DateTimeOffset? lastFrame;
    long frames;
    CancellationToken lifetime;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken){lifetime=stoppingToken;try{await Task.Delay(Timeout.Infinite,stoppingToken);}catch(OperationCanceledException){} finally{await command.WaitAsync();try{await End();}finally{command.Release();}}}
    static DateTimeOffset Ist(DateTimeOffset d)=>d.ToOffset(TimeSpan.FromMinutes(330));
    static bool Hours(DateTimeOffset n)=>n.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)&&n.TimeOfDay>=new TimeSpan(9,15,0)&&n.TimeOfDay<new TimeSpan(15,30,0);
    void State(string s,string? n=null){lock(gate){state=s;note=n;}}
    public object Read(){lock(gate){var now=DateTimeOffset.UtcNow;var ist=Ist(now);return new{state,note,marketHours=Hours(ist),now=ist,lastFrame,frames,subscriptions=universe.Length,quotes=universe.Select(c=>{
        ticks.TryGetValue(c.Token,out var t);var age=t?.ExchangeTime is {} ex?(now-ex).TotalSeconds:(double?)null;
        bool fresh=state=="Streaming"&&Hours(ist)&&t!=null&&age is >=-2 and <=5&&(now-t.ReceivedAt).TotalSeconds<=5;
        return new{c.Token,c.Symbol,c.Index,c.Expiry,c.Right,c.Strike,c.LotSize,tick=t,ageSeconds=age,fresh,depthReady=fresh&&t?.Bid>0&&t?.Ask>=t?.Bid&&c.LotSize is >0&&BookDepth.Quantity(t?.Bids)>=c.LotSize&&BookDepth.Quantity(t?.Asks)>=c.LotSize};
    }).ToArray()};}}
    static IEnumerable<WatchContract> FromSnapshot(JsonElement snapshot,string index){
        var list=new List<JsonElement>{snapshot.GetProperty("spot"),snapshot.GetProperty("vix")};var fut=snapshot.GetProperty("future");if(fut.ValueKind==JsonValueKind.Object)list.Add(fut);list.AddRange(snapshot.GetProperty("options").EnumerateArray());
        foreach(var q in list){if(q.GetProperty("instrumentToken").ValueKind!=JsonValueKind.Number||!q.GetProperty("instrumentToken").TryGetInt64(out var token)||token<=0)continue;
            string? S(string n)=>q.GetProperty(n).ValueKind==JsonValueKind.String?q.GetProperty(n).GetString():null;
            decimal? D(string n)=>q.GetProperty(n).ValueKind==JsonValueKind.Number?q.GetProperty(n).GetDecimal():null;
            yield return new(token,S("symbol")!,index,S("expiry"),S("right"),D("strike"),(int?)D("lotSize"));}
    }
    public async Task<object> StartFeed(CancellationToken ct,WatchContract[]? pinned=null){await command.WaitAsync(ct);try{
        await End(); State("Preparing");
        try{var uri=kite.StreamUri();var all=new List<WatchContract>();var expiriesToday=new List<string>();foreach(var index in new[]{"NIFTY","SENSEX"}){
            var snapshot=JsonSerializer.SerializeToElement(await kite.Snapshot(index,null,ct,strikeCount:41));all.AddRange(FromSnapshot(snapshot,index));if(snapshot.GetProperty("indexExpiryToday").GetBoolean())expiriesToday.Add(index);}
            var selected=all.Concat(pinned??Array.Empty<WatchContract>()).DistinctBy(c=>c.Token).ToArray();if(selected.Length==0||selected.Length>200||!kite.SameSession(uri))throw new InvalidOperationException("No valid watchlist or Kite session changed.");
            lock(gate){watchDay=DateOnly.FromDateTime(Ist(DateTimeOffset.UtcNow).Date);expiringToday.Clear();foreach(var i in expiriesToday)expiringToday.Add(i);universe=selected;ticks.Clear();observed.Clear();frames=0;lastFrame=null;state="Connecting";note=null;}
            run=CancellationTokenSource.CreateLinkedTokenSource(lifetime);var token=run.Token;
            receiver=Task.Run(()=>ReceiveLoop(uri,selected,token),CancellationToken.None);return Read();
        }catch{State("Stopped","Could not prepare both index watchlists.");throw;}
    }finally{command.Release();}}
    public async Task<object> StopFeed(CancellationToken ct){await command.WaitAsync(ct);try{await End();return Read();}finally{command.Release();}}
    async Task End(){if(run!=null){run.Cancel();if(receiver!=null)try{await receiver;}catch(OperationCanceledException){}run.Dispose();run=null;receiver=null;}lock(gate){state="Stopped";note=null;ticks.Clear();observed.Clear();lastFrame=null;universe=[];frames=0;}}
    async Task ReceiveLoop(Uri uri,WatchContract[] selected,CancellationToken ct){
        var tokens=selected.Select(x=>x.Token).ToArray();var allowed=tokens.ToHashSet();int failures=0;
        while(!ct.IsCancellationRequested){
            if(!kite.SameSession(uri)){State("Stopped","Kite session changed. Start feed again.");return;}
            try{
                ticks.Clear();observed.Clear();using var ws=new ClientWebSocket();using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct)){timeout.CancelAfter(TimeSpan.FromSeconds(15));await ws.ConnectAsync(uri,timeout.Token);}
                async Task Send(object msg){using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(10));await ws.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(msg)),WebSocketMessageType.Text,true,timeout.Token);}
                await Send(new{a="subscribe",v=tokens});await Send(new{a="mode",v=new object[]{"full",tokens}});State("Waiting for ticks");
                var buffer=new byte[65536];
                while(!ct.IsCancellationRequested&&kite.SameSession(uri)){
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));using var message=new MemoryStream();WebSocketReceiveResult r;
                    do{r=await ws.ReceiveAsync(new ArraySegment<byte>(buffer),timeout.Token);if(r.MessageType==WebSocketMessageType.Close)throw new IOException("Closed");message.Write(buffer,0,r.Count);if(message.Length>2_000_000)throw new IOException("Frame too large");}while(!r.EndOfMessage);
                    var received=DateTimeOffset.UtcNow;lock(gate){lastFrame=received;frames++;}
                    if(r.MessageType==WebSocketMessageType.Text){using var json=JsonDocument.Parse(message.ToArray());if(json.RootElement.TryGetProperty("type",out var type)&&type.GetString()=="error")throw new IOException("Broker stream error");continue;}
                    var batch=KitePackets.Parse(message.ToArray(),received);foreach(var t in batch)if(allowed.Contains(t.Token))ticks.AddOrUpdate(t.Token,t,(_,old)=>old.ExchangeTime is {} a&&t.ExchangeTime is {} b&&a>b?old:t);
                    foreach(var t in batch){var c=selected.FirstOrDefault(x=>x.Token==t.Token);if(c?.Symbol is "NSE:NIFTY 50" or "BSE:SENSEX")observed.Add(c.Symbol,t);}
                    if(batch.Count>0){failures=0;State("Streaming");}
                }
                State("Stopped","Kite session changed. Start feed again.");return;
            }catch(Exception) when(ct.IsCancellationRequested){return;}
            catch(Exception){ticks.Clear();observed.Clear();failures++;State("Reconnecting","Stream interrupted. No quotes are usable during reconnect.");if(failures>=6){State("Stopped","Repeated stream failures; verify session and restart feed.");return;}try{await Task.Delay(TimeSpan.FromSeconds(Math.Min(30,1<<failures)),ct);}catch(OperationCanceledException){return;}}
        }
    }
}

record FeedQuote(WatchContract Contract,MarketTick? Tick,bool Fresh);
record FeedView(DateTimeOffset Now,bool Ready,DateOnly Day,string[] Expiring,FeedQuote[] Quotes);
