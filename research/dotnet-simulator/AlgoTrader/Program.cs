using AlgoTrader;

var builder = WebApplication.CreateBuilder(args.Where(a => a != "--self-test").ToArray());
var settings = builder.Configuration.GetSection("Trading").Get<TradingSettings>() ?? new TradingSettings();
settings.Validate();
if (args.Contains("--self-test")) { SelfTests.Run(settings); return; }
builder.WebHost.UseUrls("http://127.0.0.1:5074");
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new PaperEngine(settings, Path.Combine(builder.Environment.ContentRootPath,"data","session.json")));
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/state", (PaperEngine engine) => engine.View());
app.MapPost("/api/signal", (SignalRequest request, PaperEngine engine) => Execute(() => engine.Signal(request)));
app.MapPost("/api/approve", (ApprovalRequest request, PaperEngine engine) => Execute(() => engine.Approve(request)));
app.MapPost("/api/reject", (PaperEngine engine) => Execute(engine.Reject));
app.MapPost("/api/tick", (TickRequest request, PaperEngine engine) => Execute(() => engine.Tick(request)));
app.MapPost("/api/exit", (PaperEngine engine) => Execute(engine.ManualExit));
app.Run();

static IResult Execute(Func<object> action)
{
    try { return Results.Ok(action()); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
}
