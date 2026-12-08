using System.Text.Json;

if(args.Contains("--research-self-test")){ForwardSignals.SelfTest();Technical.SelfTest();KitePackets.SelfTest();Quant.SelfTest();HistoricalReplay.SelfTest();OpenInterestService.SelfTest();SentimentService.SelfTest();ExternalEvidence.SelfTest();return;}
if(args.Contains("--forward-self-test")){ForwardSignals.SelfTest();return;}
if(args.Contains("--indicator-self-test")){Technical.SelfTest();return;}
if(args.Contains("--stream-self-test")){KitePackets.SelfTest();return;}
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<KiteReadOnly>(optional: true);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton<KiteReadOnly>();
builder.Services.AddSingleton<KiteStream>();
builder.Services.AddSingleton<TechnicalService>();
builder.Services.AddHostedService<KiteStream>(sp=>sp.GetRequiredService<KiteStream>());
builder.WebHost.UseUrls("http://127.0.0.1:5075");
builder.Services.AddSingleton(new PaperJournal(Path.Combine(builder.Environment.ContentRootPath,"data","paper.json")));
builder.Services.AddSingleton<OpenInterestService>();
builder.Services.AddHostedService<OpenInterestService>(sp=>sp.GetRequiredService<OpenInterestService>());
builder.Services.AddSingleton<SentimentService>();
builder.Services.AddHostedService<ExternalEvidence>();
builder.Services.AddSingleton<ParticipationService>();
builder.Services.AddHostedService<ParticipationService>(sp=>sp.GetRequiredService<ParticipationService>());
builder.Services.AddSingleton<ResearchPaper>();
builder.Services.AddHostedService<ResearchPaper>(sp=>sp.GetRequiredService<ResearchPaper>());
builder.Services.AddSingleton<BacktestService>();
builder.Services.AddSingleton<MarketArchive>();
builder.Services.AddHostedService<MarketArchive>(sp=>sp.GetRequiredService<MarketArchive>());
builder.Services.AddSingleton<ForwardSignals>();
builder.Services.AddHostedService<ForwardSignals>(sp => sp.GetRequiredService<ForwardSignals>());
var app = builder.Build();
app.MapGet("/api/research/forward", (string index, ForwardSignals signals) => signals.Report(index));
app.MapGet("/api/state", (PaperJournal j) => j.Read());
app.MapPost("/api/preview", () => Results.BadRequest(new{error="Legacy entry disabled in V7; use research panel."}));
app.MapPost("/api/approve", () => Results.BadRequest(new{error="Legacy entry disabled in V7; use research panel."}));
app.MapPost("/api/mark", (Mark m, PaperJournal j) => Try(() => j.Update(m,false)));
app.MapPost("/api/exit", (Mark m, PaperJournal j) => Try(() => j.Update(m,true)));
app.MapPost("/api/skip", (Skip s, PaperJournal j) => Try(() => j.Skip(s.Reason)));
app.MapGet("/api/kite/status", (KiteReadOnly k) => k.Status());
app.MapGet("/api/kite/login", (KiteReadOnly k) => Try(k.LoginLink));
app.MapGet("/kite/callback", (HttpContext context) => { context.Response.Headers["Cache-Control"]="no-store"; context.Response.Headers["Referrer-Policy"]="no-referrer"; return Results.Content("<html><head><title>Kite login callback</title></head><body><h2>Kite callback received</h2><p>Copy only the request_token value from this address bar into your local AlgoTrader dashboard, then close this tab. Never send the token in chat.</p></body></html>","text/html"); });
app.MapPost("/api/kite/connect", (KiteToken t, KiteReadOnly k, HttpContext ctx, CancellationToken ct) => Local(ctx)? TryAsync(()=>k.Connect(t.RequestToken,ct)):Task.FromResult<IResult>(Results.StatusCode(403)));
app.MapPost("/api/kite/disconnect", (KiteReadOnly k,HttpContext ctx,CancellationToken ct) => Local(ctx)? TryAsync(()=>k.Disconnect(ct)):Task.FromResult<IResult>(Results.StatusCode(403)));
app.MapGet("/api/kite/snapshot", (string index, DateOnly? expiry,KiteReadOnly k,CancellationToken ct) => TryAsync(()=>k.Snapshot(index,expiry,ct)));
app.MapGet("/api/kite/stream", (KiteStream s) => s.Read());
app.MapPost("/api/kite/stream/start", (KiteStream s,ResearchPaper p,HttpContext ctx,CancellationToken ct)=>Local(ctx)?TryAsync(()=>s.StartFeed(ct,p.Pinned())):Task.FromResult<IResult>(Results.StatusCode(403)));
app.MapPost("/api/kite/stream/stop", (KiteStream s,HttpContext ctx,CancellationToken ct)=>Local(ctx)?TryAsync(()=>s.StopFeed(ct)):Task.FromResult<IResult>(Results.StatusCode(403)));
app.MapGet("/api/kite/technical", (string index,TechnicalService t,CancellationToken ct)=>TryAsync(async ()=>await t.Refresh(index,ct)));
app.MapGet("/api/kite/live-bars", (KiteStream s)=>s.LiveBars());
app.MapGet("/api/research/state",(ResearchPaper p)=>p.Read());
app.MapGet("/api/research/journal",(ResearchPaper p)=>p.Export());
app.MapPost("/api/research/arm",(ResearchArm a,ResearchPaper p,HttpContext ctx)=>Local(ctx)?Try(()=>p.Arm(a.Confirmed)):Results.StatusCode(403));
app.MapPost("/api/research/disarm",(ResearchPaper p,HttpContext ctx)=>Local(ctx)?Try(p.Disarm):Results.StatusCode(403));
app.MapPost("/api/research/exit",(ResearchPaper p,HttpContext ctx)=>Local(ctx)?Try(p.CloseNow):Results.StatusCode(403));
app.MapGet("/api/backtest/state",(BacktestService b)=>b.Read(false));
app.MapGet("/api/backtest/report",(BacktestService b)=>b.Read());
app.MapGet("/api/backtest/previous",(BacktestService b)=>Try(b.Previous));
app.MapPost("/api/backtest/start",(BacktestRequest q,BacktestService b,HttpContext ctx)=>Local(ctx)?Try(()=>b.Start(q)):Results.StatusCode(403));
app.MapPost("/api/backtest/cancel",(BacktestService b,HttpContext ctx)=>Local(ctx)?Try(b.Cancel):Results.StatusCode(403));
app.MapGet("/api/backtest/sample",(BacktestService b)=>b.Sample());
app.MapGet("/api/archive/state",(MarketArchive a)=>a.Read());
app.MapPost("/api/archive/set",(ArchiveRequest r,MarketArchive a,HttpContext ctx)=>Local(ctx)?Try(()=>a.Set(r)):Results.StatusCode(403));
app.MapGet("/api/evidence/oi",(OpenInterestService o)=>o.Read());
app.MapGet("/api/evidence/cues",(SentimentService s)=>s.Read());

app.Run();
static bool Local(HttpContext ctx)=>ctx.Request.Headers["X-AlgoTrader-Local"]=="1";
static async Task<IResult> TryAsync(Func<Task<object>> f){try{return Results.Ok(await f());}catch(InvalidOperationException e){return Results.BadRequest(new{error=e.Message});}catch(Exception){return Results.BadRequest(new{error="Market data request failed. Check connectivity, session and configuration."});}}

static IResult Try(Func<object> f) { try { return Results.Ok(f()); } catch(InvalidOperationException e) { return Results.BadRequest(new { error=e.Message }); } }

record Leg(string Right,string Side,decimal Strike,decimal Bid,decimal Ask);
record Entry(string Index,string Strategy,DateOnly Expiry,int LotSize,decimal Margin,decimal Cost,bool Checked,Leg[] Legs);
record Approval(Guid Id,Entry Fresh);
record Mark(Guid PositionId,Leg[] Legs);
record Skip(string Reason);
record Position(Guid Id,Entry Entry,DateTimeOffset Opened,decimal Credit,decimal MaxLoss,decimal MaxProfit,decimal Stop,decimal Pnl,decimal Peak,decimal Floor,bool Trailing,DateTimeOffset Marked,Leg[] Quotes);
record Closed(Position Position,DateTimeOffset ClosedAt,string Reason);
record Event(DateTimeOffset Time,string Kind,object Details);
record Pending(Guid Id,Entry Entry,Position Preview,DateTimeOffset Expires);
class Store { public Position? Active {get;set;} public List<Closed> Closed {get;set;}=[]; public List<Event> Events {get;set;}=[]; }
class PaperJournal(string path)
{
    private readonly object gate=new();
    private readonly Store store=File.Exists(path)? JsonSerializer.Deserialize<Store>(File.ReadAllText(path)) ?? throw new InvalidOperationException("Invalid journal"):new();
    private Pending? pending;
    private static DateTimeOffset Now()=>DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5));
    private static bool Window(DateTimeOffset n)=>n.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && n.TimeOfDay>=new TimeSpan(9,45,0) && n.TimeOfDay<new TimeSpan(11,45,0);
    private void Save(){ Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path+".tmp",JsonSerializer.Serialize(store,new JsonSerializerOptions{WriteIndented=true})); File.Move(path+".tmp",path,true); }
    private void Log(string kind,object detail)=>store.Events.Add(new(Now(),kind,detail));
    private object Snapshot()=>new { mode="MANUAL PAPER ONLY", now=Now(), active=store.Active, closed=store.Closed.ToArray(), events=store.Events.ToArray(), pending, entryWindow=Window(Now()), exitDue=store.Active is {} p && (p.Opened.Date!=Now().Date || Now().TimeOfDay>=new TimeSpan(15,10,0)) };
    public bool HasActive(){lock(gate)return store.Active!=null;}
    public object Read(){lock(gate)return Snapshot();}
    private void Gate(){var n=Now(); if(!Window(n))throw new InvalidOperationException("Entry window is 09:45–11:45 IST, weekdays only."); if(store.Active!=null || store.Closed.Any(c=>c.Position.Opened.Date==n.Date || c.ClosedAt.Date==n.Date))throw new InvalidOperationException("Only one paper trade per day; close existing position first.");}
    private static void Quotes(Leg[] legs){if(legs==null || legs.Any(l=>l.Bid<=0 || l.Ask<l.Bid || l.Strike<=0 || l.Right is not ("CE" or "PE") || l.Side is not ("BUY" or "SELL")))throw new InvalidOperationException("Invalid strikes or bid/ask quotes.");}
    private static decimal Debit(Leg[] legs)=>legs.Sum(l=>l.Side=="SELL"?l.Ask:-l.Bid);
    private static Position Validate(Entry e,Guid id){
        var n=Now(); if(!e.Checked || e.Index is not ("NIFTY" or "SENSEX") || e.Expiry<=DateOnly.FromDateTime(n.Date) || e.LotSize<=0 || e.LotSize>1000 || e.Margin<=0 || e.Margin>1250000 || e.Cost<0)throw new InvalidOperationException("Verify index expiry/event, lot size, margin and costs. One lot only; margin <= 12.5 lakh.");
        Quotes(e.Legs); string[] rights=e.Strategy switch {"BullPut"=>["PE"],"BearCall"=>["CE"],"IronCondor" or "IronButterfly"=>["PE","CE"],_=>throw new InvalidOperationException("Unknown strategy")};
        if(e.Legs.Length!=rights.Length*2)throw new InvalidOperationException("Incorrect leg count.");
        var widths=new List<decimal>(); var shorts=new Dictionary<string,decimal>();
        foreach(var r in rights){var b=e.Legs.Where(l=>l.Right==r && l.Side=="BUY").ToArray();var s=e.Legs.Where(l=>l.Right==r && l.Side=="SELL").ToArray();if(b.Length!=1||s.Length!=1)throw new InvalidOperationException("Require one long hedge and one short per option right.");widths.Add(r=="PE"?s[0].Strike-b[0].Strike:b[0].Strike-s[0].Strike);shorts[r]=s[0].Strike;}
        var width=widths[0]; if(width<=0||widths.Any(w=>w!=width)||(e.Strategy=="IronCondor"&&shorts["PE"]>=shorts["CE"])||(e.Strategy=="IronButterfly"&&shorts["PE"]!=shorts["CE"]))throw new InvalidOperationException("Invalid equal-width hedge geometry.");
        var credit=e.Legs.Sum(l=>l.Side=="SELL"?l.Bid:-l.Ask);var stop=Math.Min(e.Margin*.01m,3750m);var maxloss=(width-credit)*e.LotSize+e.Cost;var maxprofit=credit*e.LotSize-e.Cost;var pnl=(credit-Debit(e.Legs))*e.LotSize-e.Cost;
        if(credit<width*.2m||credit>=width||maxloss>12500||maxprofit<e.Margin*.005m||e.Cost>=stop||pnl<=-stop)throw new InvalidOperationException("Credit, maximum loss, target feasibility or initial spread/cost gate failed.");
        return new(id,e,n,credit,maxloss,maxprofit,stop,pnl,pnl,-stop,false,n,e.Legs);
    }
    public object Preview(Entry e){lock(gate){pending=null;Gate();var id=Guid.NewGuid();var p=Validate(e,id);pending=new(id,e,p,Now().AddSeconds(30));Log("Preview",pending);Save();return Snapshot();}}
    public object Approve(Approval a){lock(gate){var p=pending;pending=null;Gate();if(p==null||p.Id!=a.Id||Now()>=p.Expires)throw new InvalidOperationException("Approval expired; preview fresh quotes.");var e=a.Fresh;var old=p.Entry;if(e.Index!=old.Index||e.Strategy!=old.Strategy||e.Expiry!=old.Expiry||e.LotSize!=old.LotSize||e.Margin!=old.Margin||e.Cost!=old.Cost||!Same(e.Legs,old.Legs))throw new InvalidOperationException("Trade details changed; preview again.");var fresh=Validate(e,a.Id);if(fresh.Credit<p.Preview.Credit*.9m||fresh.MaxLoss>p.Preview.MaxLoss)throw new InvalidOperationException("Credit/risk worsened; preview again.");store.Active=fresh;Log("PaperEntry",fresh);Save();return Snapshot();}}
    private static bool Same(Leg[] a,Leg[] b)=>a!=null&&b!=null&&a.Length==b.Length&&a.Zip(b).All(pair=>pair.First.Right==pair.Second.Right&&pair.First.Side==pair.Second.Side&&pair.First.Strike==pair.Second.Strike);
    public object Update(Mark m,bool manual){lock(gate){var p=store.Active??throw new InvalidOperationException("No active paper position.");if(m.PositionId!=p.Id||!Same(m.Legs,p.Entry.Legs))throw new InvalidOperationException("Quotes do not match active fixed strikes.");Quotes(m.Legs);var n=Now();var pnl=(p.Credit-Debit(m.Legs))*p.Entry.LotSize-p.Entry.Cost;var peak=Math.Max(p.Peak,pnl);var trail=p.Trailing||peak>=p.Entry.Margin*.005m;var floor=trail?Math.Max(p.Floor,peak-p.Entry.Margin*(peak >= p.Entry.Margin * .01m ? .0015m : .002m)):p.Floor;p=p with {Pnl=pnl,Peak=peak,Floor=floor,Trailing=trail,Marked=n,Quotes=m.Legs};Log("Mark",p);string? reason=manual?"ManualExit":n.Date!=p.Opened.Date||n.TimeOfDay>=new TimeSpan(15,10,0)?"TimeExit":pnl<=floor?(trail?"TrailingStop":"InitialStop"):null;if(reason!=null){store.Closed.Add(new(p,n,reason));store.Active=null;Log("PaperExit",store.Closed[^1]);}else store.Active=p;Save();return Snapshot();}}
    public object Skip(string reason){lock(gate){if(string.IsNullOrWhiteSpace(reason))throw new InvalidOperationException("Enter a reason.");Log("Skip",reason);Save();return Snapshot();}}
}
