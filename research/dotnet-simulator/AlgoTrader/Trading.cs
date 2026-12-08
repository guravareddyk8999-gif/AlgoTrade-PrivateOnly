using System.Text.Json;

namespace AlgoTrader;

public sealed class TradingSettings
{
    public decimal Capital { get; set; } = 2500000;
    public decimal MonthlyObjectiveLow { get; set; } = .03m;
    public decimal MonthlyObjectiveHigh { get; set; } = .05m;
    public int MinConfidence { get; set; } = 70;
    public int ReentryAbove { get; set; } = 90;
    public int MaxTrades { get; set; } = 2;
    public decimal StopOnMargin { get; set; } = .01m;
    public decimal TrailActivation { get; set; } = .005m;
    public decimal TrailGap { get; set; } = .002m;
    public decimal TightTrailGap { get; set; } = .0015m;
    public decimal TightTrailAt { get; set; } = .01m;
    public decimal PlannedTradeLossCap { get; set; } = 3750;
    public decimal DailyLossCap { get; set; } = 12500;
    public decimal MaxSpreadLossCap { get; set; } = 12500;
    public decimal WeeklyLossCap { get; set; } = 37500;
    public decimal MonthlyDrawdownCap { get; set; } = 75000;
    public int ApprovalSeconds { get; set; } = 30;
    public decimal CreditDeterioration { get; set; } = .10m;
    public int CooldownMinutes { get; set; } = 15;
    public int EntryStartMinute { get; set; } = 585;
    public int EntryEndMinute { get; set; } = 705;
    public int ExitMinute { get; set; } = 910;
    public void Validate()
    {
        if (Capital <= 0 || MonthlyObjectiveLow <= 0 || MonthlyObjectiveHigh < MonthlyObjectiveLow ||
            MinConfidence != 70 || ReentryAbove != 90 || MaxTrades != 2 ||
            StopOnMargin <= 0 || StopOnMargin > .01m || TrailActivation <= 0 || TrailGap <= 0 ||
            TrailGap >= TrailActivation || TightTrailGap <= 0 || TightTrailGap > TrailGap || TightTrailAt < TrailActivation ||
            PlannedTradeLossCap <= 0 || DailyLossCap <= 0 || MaxSpreadLossCap <= 0 || WeeklyLossCap <= 0 || MonthlyDrawdownCap <= 0 ||
            ApprovalSeconds <= 0 || CreditDeterioration < 0 || CreditDeterioration >= 1 || CooldownMinutes < 0 ||
            EntryStartMinute < 0 || EntryEndMinute <= EntryStartMinute || ExitMinute <= EntryEndMinute || ExitMinute >= 1440)
            throw new InvalidOperationException("Invalid paper trading configuration.");
    }
}

// All prices, scores, contract metadata and margins in this milestone are supplied by a simulator.
public sealed record SignalRequest(string Index, string Strategy, int Confidence, int OpposingConfidence,
    bool ExpiryDay, bool EventBlocked, int LotSize, decimal WingWidth, decimal CreditPerUnit,
    decimal MarginPerLot, decimal RoundTripCostPerLot, int LiquidLots);
public sealed record ApprovalRequest(Guid SignalId, decimal CurrentCredit);
public sealed record TickRequest(int Minutes, decimal ExitDebit);
public sealed record Sizing(int Lots, decimal Margin, decimal Stop, decimal MaxLoss, decimal MaxNetProfit,
    decimal Activation, decimal Costs, decimal MarginCeiling);
public sealed record Candidate(Guid Id, SignalRequest Request, Sizing Size, int Minute, DateTimeOffset ExpiresUtc);
public sealed record Position(Guid Id, SignalRequest Request, Sizing Size, int EntryMinute,
    decimal EntryCredit, decimal ExitDebit, decimal NetPnl, decimal PeakPnl, decimal ExitFloor, bool Trailing);
public sealed record ClosedTrade(Position Position, int ExitMinute, string Reason);
public sealed record JournalEvent(DateTimeOffset Utc, int Minute, string Kind, string Message, JsonElement Details);
public sealed class Session
{
    public int Minute { get; set; } = 585;
    public Candidate? Pending { get; set; }
    public Position? Active { get; set; }
    public List<ClosedTrade> Closed { get; set; } = new();
    public List<JournalEvent> Journal { get; set; } = new();
}

public static class RiskEngine
{
    public static decimal Allocation(int c) => c switch { <70=>0, <75=>.50m, <80=>.55m, <85=>.60m, <90=>.65m, <95=>.75m, _=>.80m };
    public static Sizing Size(TradingSettings s, SignalRequest r, decimal remaining)
    {
        if (r.Index is not ("NIFTY" or "SENSEX") || r.Strategy is not ("BullPut" or "BearCall" or "IronCondor" or "IronButterfly"))
            throw new InvalidOperationException("Unsupported simulated index or strategy.");
        if (r.Confidence < s.MinConfidence || r.Confidence > 100 || r.OpposingConfidence < 0 || r.OpposingConfidence > 100 || r.Confidence-r.OpposingConfidence < 20)
            throw new InvalidOperationException("Confidence gate failed (minimum 70 and 20-point lead).");
        if (r.Strategy == "IronButterfly" && r.Confidence < 90) throw new InvalidOperationException("Iron butterfly requires confidence of at least 90.");
        if (r.ExpiryDay || r.EventBlocked) throw new InvalidOperationException("Expiry/event gate blocked the trade.");
        if (r.LotSize <= 0 || r.LotSize > 1000 || r.WingWidth <= 0 || r.WingWidth > 10000 || r.CreditPerUnit <= 0 || r.CreditPerUnit >= r.WingWidth ||
            r.MarginPerLot <= 0 || r.MarginPerLot > s.Capital || r.RoundTripCostPerLot < 0 || r.RoundTripCostPerLot > 100000 || r.LiquidLots <= 0 || r.LiquidLots > 10000)
            throw new InvalidOperationException("Invalid simulated quote, equal-wing width, lot size, margin, costs or depth.");
        if (r.CreditPerUnit < r.WingWidth*.20m) throw new InvalidOperationException("Credit below 20% of wing width.");
        var maxLossLot=(r.WingWidth-r.CreditPerUnit)*r.LotSize+r.RoundTripCostPerLot;
        var maxProfitLot=r.CreditPerUnit*r.LotSize-r.RoundTripCostPerLot;
        var ceiling=s.Capital*Allocation(r.Confidence);
        var maxLossBudget=Math.Min(s.MaxSpreadLossCap,remaining);
        var stopBudget=Math.Min(s.PlannedTradeLossCap,remaining);
        // Do not allow an entry that immediately sits at or below its stop due to costs.
        if (stopBudget <= 0 || maxLossBudget <= 0 || maxProfitLot < r.MarginPerLot*s.TrailActivation || r.RoundTripCostPerLot >= r.MarginPerLot*s.StopOnMargin)
            throw new InvalidOperationException("Insufficient risk budget or maximum profit cannot reach the trailing threshold.");
        var permitted=Math.Min(r.LiquidLots, Math.Min(ceiling/r.MarginPerLot,maxLossBudget/maxLossLot));
        var n=(int)Math.Floor(permitted);
        // The fixed rupee stop can be tighter than 1% of margin; size down to keep the configured 1% trigger within cap.
        n=(int)Math.Min(n, Math.Floor(stopBudget/(r.MarginPerLot*s.StopOnMargin)));
        if(n<=0) throw new InvalidOperationException("No whole lot fits all margin, loss and liquidity limits.");
        var margin=n*r.MarginPerLot;
        return new(n,margin,Math.Min(stopBudget,margin*s.StopOnMargin),n*maxLossLot,n*maxProfitLot,margin*s.TrailActivation,n*r.RoundTripCostPerLot,ceiling);
    }
    public static Position Mark(TradingSettings s, Position p, decimal debit)
    {
        if(debit<0 || debit>p.Request.WingWidth) throw new InvalidOperationException("Synthetic exit debit must be between zero and the wing width. Real execution can exceed this range.");
        var pnl=(p.EntryCredit-debit)*p.Request.LotSize*p.Size.Lots-p.Size.Costs;
        var peak=Math.Max(p.PeakPnl,pnl);
        var trailing=p.Trailing || peak>=p.Size.Activation;
        var floor=p.ExitFloor;
        if(trailing)
        {
            var gap=peak>=p.Size.Margin*s.TightTrailAt?s.TightTrailGap:s.TrailGap;
            floor=Math.Max(floor,peak-p.Size.Margin*gap);
        }
        return p with { ExitDebit=debit, NetPnl=pnl, PeakPnl=peak, ExitFloor=floor, Trailing=trailing };
    }
}

public sealed class PaperEngine
{
    private readonly object gate = new();
    private readonly TradingSettings settings;
    private readonly string? path;
    private Session state;
    public PaperEngine(TradingSettings settings,string? path)
    {
        this.settings=settings; this.path=path;
        state=path!=null && File.Exists(path)?JsonSerializer.Deserialize<Session>(File.ReadAllText(path)) ?? throw new InvalidOperationException("Invalid persisted session."):new Session { Minute=settings.EntryStartMinute };
        // Never silently resume a pending approval after process restart.
        if(state.Pending!=null) { state.Pending=null; Log("ApprovalCancelled","Restart invalidated pending approval",new { }); Save(); }
    }
    private decimal Remaining()=>Math.Max(0,settings.DailyLossCap-state.Closed.Sum(c=>Math.Max(0,-c.Position.NetPnl)));
    private void Log(string kind,string message,object details)=>state.Journal.Add(new(DateTimeOffset.UtcNow,state.Minute,kind,message,JsonSerializer.SerializeToElement(details)));
    private void Save()
    {
        if(path==null)return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp=path+".tmp"; File.WriteAllText(temp,JsonSerializer.Serialize(state,new JsonSerializerOptions{WriteIndented=true})); File.Move(temp,path,true);
    }
    private object Snapshot()=>new { mode="PAPER / SYNTHETIC DATA", settings, remainingDailyLossBudget=Remaining(), state=JsonSerializer.SerializeToElement(state,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}) };
    public object View(){lock(gate)return Snapshot();}
    private void EntryGate(SignalRequest r)
    {
        if(state.Active!=null || state.Minute<settings.EntryStartMinute || state.Minute>=settings.EntryEndMinute || state.Closed.Count>=settings.MaxTrades)
            throw new InvalidOperationException("Active position, trade count or entry time gate blocked entry.");
        if(state.Closed.Count>0)
        {
            var previous=state.Closed[^1];
            if(previous.Position.NetPnl<=0 || r.Confidence<=settings.ReentryAbove || state.Minute-previous.ExitMinute<settings.CooldownMinutes)
                throw new InvalidOperationException("Re-entry needs a profitable first exit, confidence strictly above 90 and 15-minute cooldown.");
        }
    }
    public object Signal(SignalRequest r)
    {
        lock(gate)
        {
            try { EntryGate(r); var size=RiskEngine.Size(settings,r,Remaining());
                state.Pending=new Candidate(Guid.NewGuid(),r,size,state.Minute,DateTimeOffset.UtcNow.AddSeconds(settings.ApprovalSeconds));
                Log("Signal","Synthetic candidate awaiting approval",state.Pending); Save(); return Snapshot(); }
            catch(InvalidOperationException ex) { state.Pending=null; Log("SignalRejected",ex.Message,r); Save(); throw; }
        }
    }
    public object Approve(ApprovalRequest r)
    {
        lock(gate)
        {
            var c=state.Pending;
            try
            {
                if(c==null || c.Id!=r.SignalId || DateTimeOffset.UtcNow>=c.ExpiresUtc || c.Minute!=state.Minute) throw new InvalidOperationException("Missing, changed or expired approval; request a fresh signal.");
                EntryGate(c.Request);
                if(r.CurrentCredit<c.Request.CreditPerUnit*(1-settings.CreditDeterioration)) throw new InvalidOperationException("Credit deteriorated beyond tolerance.");
                var current=c.Request with {CreditPerUnit=r.CurrentCredit};
                var size=RiskEngine.Size(settings,current,Remaining());
                if(size.Lots!=c.Size.Lots || size.MaxLoss>c.Size.MaxLoss || size.Stop>c.Size.Stop) throw new InvalidOperationException("Quantity or risk changed; obtain fresh approval.");
                var p=new Position(c.Id,current,size,state.Minute,current.CreditPerUnit,current.CreditPerUnit,-size.Costs,-size.Costs,-size.Stop,false);
                state.Active=p; state.Pending=null; Log("PaperEntry","Synthetic atomic spread fill; no broker order",p); Save(); return Snapshot();
            }
            catch(InvalidOperationException ex){state.Pending=null;Log("ApprovalRejected",ex.Message,r);Save();throw;}
        }
    }
    public object Reject(){lock(gate){if(state.Pending!=null){Log("UserRejected","User rejected paper signal",state.Pending);state.Pending=null;Save();}return Snapshot();}}
    public object Tick(TickRequest r)
    {
        lock(gate)
        {
            if(r.Minutes<0 || r.Minutes>settings.ExitMinute-state.Minute) throw new InvalidOperationException("Advance within this simulated session only.");
            var marked=state.Active==null?null:RiskEngine.Mark(settings,state.Active,r.ExitDebit);
            state.Minute+=r.Minutes;
            if(r.Minutes>0 && state.Pending!=null){Log("ApprovalCancelled","Simulation clock changed",state.Pending);state.Pending=null;}
            if(marked!=null){state.Active=marked;Log("Mark","Synthetic spread exit debit",marked);
                if(marked.NetPnl<=marked.ExitFloor) Close(marked.Trailing?"TrailingStop":"InitialStop");
                else if(state.Minute>=settings.ExitMinute) Close("MandatoryTimeExit");}
            Save(); return Snapshot();
        }
    }
    public object ManualExit(){lock(gate){if(state.Active==null)throw new InvalidOperationException("No active paper position.");Close("ManualExitAtLastSyntheticMark");Save();return Snapshot();}}
    private void Close(string reason){var p=state.Active!;var closed=new ClosedTrade(p,state.Minute,reason);state.Closed.Add(closed);state.Active=null;Log("PaperExit",reason,closed);}
}
