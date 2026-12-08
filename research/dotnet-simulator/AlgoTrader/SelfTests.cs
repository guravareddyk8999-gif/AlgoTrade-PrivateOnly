namespace AlgoTrader;

public static class SelfTests
{
    public static void Run(TradingSettings s)
    {
        var r=new SignalRequest("NIFTY","BearCall",92,50,false,false,65,100,60,60000,100,20);
        void Check(bool condition,string name){if(!condition)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);}
        void Reject(Action action,string name){try{action();}catch(InvalidOperationException){Console.WriteLine("PASS: "+name);return;}throw new Exception("FAIL: "+name);}
        var size=RiskEngine.Size(s,r,s.DailyLossCap);
        Check(size.Lots==4 && size.Margin==240000 && size.MaxLoss==10800 && size.Stop==2400 && size.Activation==1200,"Default lot sizing and risk caps");
        Check(RiskEngine.Allocation(69)==0 && RiskEngine.Allocation(70)==.5m && RiskEngine.Allocation(95)==.8m,"Allocation boundaries");
        Reject(()=>RiskEngine.Size(s,r with{Confidence=69},12500),"Low confidence rejected");
        Reject(()=>RiskEngine.Size(s,r with{ExpiryDay=true},12500),"Expiry-day rejected");
        Reject(()=>RiskEngine.Size(s,r with{Strategy="IronButterfly",Confidence=89},12500),"Butterfly threshold");
        Reject(()=>RiskEngine.Size(s,r with{CreditPerUnit=100},12500),"Invalid credit rejected");
        var p=new Position(Guid.NewGuid(),r,size,585,60,60,-400,-400,-2400,false);
        p=RiskEngine.Mark(s,p,50);
        Check(p.NetPnl==2200 && p.Trailing && p.ExitFloor==1720,"Activation and initial trail");
        p=RiskEngine.Mark(s,p,45);
        Check(p.NetPnl==3500 && p.ExitFloor==3140,"Tighter trail above 1% margin return");
        p=RiskEngine.Mark(s,p,48);
        Check(p.NetPnl==2720 && p.ExitFloor==3140 && p.NetPnl<=p.ExitFloor,"Trailing floor never falls; exit signal");
        var engine=new PaperEngine(s,null);
        Guid SignalId(){var result=System.Text.Json.JsonSerializer.SerializeToElement(engine.View());return result.GetProperty("state").GetProperty("pending").GetProperty("id").GetGuid();}
        engine.Signal(r); var id=SignalId();
        Reject(()=>engine.Approve(new(id,50)),"Deteriorated credit rejected");
        engine.Signal(r); id=SignalId(); engine.Approve(new(id,60));
        Reject(()=>engine.Approve(new(id,60)),"Duplicate approval rejected");
        engine.Tick(new(10,50)); engine.Tick(new(5,52));
        var result=System.Text.Json.JsonSerializer.SerializeToElement(engine.View()).GetProperty("state");
        Check(result.GetProperty("active").ValueKind==System.Text.Json.JsonValueKind.Null && result.GetProperty("closed")[0].GetProperty("reason").GetString()=="TrailingStop","Paper auto exit");
        Reject(()=>engine.Signal(r),"Cooldown enforced"); engine.Tick(new(15,0));
        Reject(()=>engine.Signal(r with{Confidence=90}),"Reentry strictly above 90"); engine.Signal(r); id=SignalId();engine.Approve(new(id,60)); engine.Tick(new(295,60));
        result=System.Text.Json.JsonSerializer.SerializeToElement(engine.View()).GetProperty("state");
        Check(result.GetProperty("closed")[1].GetProperty("reason").GetString()=="MandatoryTimeExit","Mandatory 15:10 exit");
        Console.WriteLine("All self-tests passed.");
    }
}
