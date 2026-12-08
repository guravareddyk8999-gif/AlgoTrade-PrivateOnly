// Paper-only simulated fills from the five visible levels, not exchange execution.
static class BookDepth
{
    public static long Quantity(DepthLevel[]? levels)=>levels?.Take(5).Where(x=>x.Price>0&&x.Quantity>0).Sum(x=>x.Quantity)??0L;
    public static bool TryFill(DepthLevel[]? levels,bool bid,long quantity,out decimal average,out decimal worst){
        average=0;worst=0;if(quantity<=0||levels==null)return false;
        long remaining=quantity;decimal total=0;
        var rows=levels.Take(5).Where(x=>x.Price>0&&x.Quantity>0);
        foreach(var row in bid?rows.OrderByDescending(x=>x.Price):rows.OrderBy(x=>x.Price)){
            long take=Math.Min(remaining,row.Quantity);total+=row.Price*take;remaining-=take;worst=row.Price;
            if(remaining==0){average=total/quantity;return true;}
        }
        average=0;worst=0;return false;
    }
}
