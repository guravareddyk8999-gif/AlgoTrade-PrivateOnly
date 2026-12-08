"""V7.1 reduced options-only replay: automatic entries, one lot, 1% margin stop / 1% starting-capital cap. Not the C# strategy."""
from pathlib import Path
import argparse,math
import pandas as pd
import numpy as np
from sample_replay import load,proxy

def indicators(f):
    b=f.resample('5min',closed='right',label='right').agg(['first','max','min','last','count']); b=b[b['count']==5].rename(columns={'first':'open','max':'high','min':'low','last':'close'}).copy(); c=b.close
    s=lambda x:x.ewm(alpha=1/14,adjust=False,min_periods=14).mean()
    delta=c.diff(); gain=s(delta.clip(lower=0)); loss=s(-delta.clip(upper=0)); b['rsi']=100-100/(1+gain/loss.replace(0,np.nan));b.loc[(loss==0)&(gain>0),'rsi']=100;b.loc[(loss==0)&(gain==0),'rsi']=50
    b['ema']=c.ewm(span=20,adjust=False,min_periods=20).mean();b['slope']=b.ema.diff()
    u=b.high.diff();v=-b.low.diff();tr=pd.concat([b.high-b.low,(b.high-c.shift()).abs(),(b.low-c.shift()).abs()],axis=1).max(axis=1);p=100*s(u.where((u>v)&(u>0),0))/s(tr);m=100*s(v.where((v>u)&(v>0),0))/s(tr);b['adx']=s(100*(p-m).abs()/(p+m).replace(0,np.nan));b['mid']=c.rolling(20).mean();b['band']=4*c.rolling(20).std(ddof=0);b['band_prev']=b.band.shift(1);return b

def scores(a,z,hi,lo):
    x=a.close; inside=lo<=x<=hi and lo<=z.close<=hi
    return {'BullPut':int(30*(x>a.ema)+20*(a.slope>0)+25*(x>hi and z.close>hi)+15*(55<=a.rsi<=75)+10*(a.adx>=25)), 'BearCall':int(30*(x<a.ema)+20*(a.slope<0)+25*(x<lo and z.close<lo)+15*(25<=a.rsi<=45)+10*(a.adx>=25)), 'Neutral':int(30*inside+25*(a.adx<20)+15*(40<=a.rsi<=60)+15*(abs(x-a.mid)<=a.band/4)+15*(a.band<=a.band_prev))}

def legs(strategy,x,dist,width):
    p=math.floor((x-dist)/50)*50;c=math.ceil((x+dist)/50)*50
    if strategy=='IronButterfly':p=c=math.floor(x/50+.5)*50
    put=[('Put',p-width,1),('Put',p,-1)];call=[('Call',c+width,1),('Call',c,-1)]
    return put if strategy=='BullPut' else call if strategy=='BearCall' else put+call

def run(d,out):
    logs=[];trades=[];daily=[];ind=[];hist=None;last_exp=None
    for day,g0 in d.groupby(d.datetime.dt.date):
        eligible=[e for e in g0.expiry.unique() if e>day]
        if not eligible:
            daily.append(dict(date=day,status="no non-expiring contract",trades=0,net_pnl=0));continue
        expiry=min(eligible);g=g0[g0.expiry==expiry];f=proxy(g);op=f.between_time('09:16','09:45');hist=pd.concat([hist,f]) if hist is not None and expiry==last_exp else f;last_exp=expiry;b=indicators(hist);today=b[b.index.date==day]
        if day in set(g0.expiry) or len(op)!=30:
            daily.append(dict(date=day,status='expiry or incomplete opening range',trades=0,net_pnl=0));continue
        hi,lo=op.max(),op.min();q=g.set_index(['datetime','right','strike_price']).sort_index();idx=set(q.index)
        def price(t,L,entry,n):
            total=0
            for r,k,s in L:
                if (t,r,k) not in idx:return None
                a=q.loc[(t,r,k)]
                if a.volume<n*65:return None
                sell=(s==-1)==entry;total+=max(0,a.close-.5) if sell else -(a.close+.5)
            return total if entry else -total
        last=None;closed=[];next_t=pd.Timestamp(f'{day} 09:45');invalid=False
        for t,a in today.iterrows():
            z=last;last=(t,a)
            if z is None or t-z[0]!=pd.Timedelta(minutes=5) or a[['ema','rsi','adx','band','band_prev','slope']].isna().any():continue
            sc=scores(a,z[1],hi,lo);ind.append(dict(time=t,proxy=a.close,ema=a.ema,rsi=a.rsi,adx=a.adx,**sc));rank=sorted(sc,key=sc.get,reverse=True);bias=rank[0];score=sc[bias]
            if not '09:45'<=t.strftime('%H:%M')<'11:45' or t<next_t or len(closed)>=2 or (closed and (closed[-1]['net_pnl']<=0 or score<=90)):continue
            if score<70 or score-sc[rank[1]]<20:continue
            if bias=='BullPut' and not(a.close>hi and z[1].close>hi):continue
            if bias=='BearCall' and not(a.close<lo and z[1].close<lo):continue
            if bias=='Neutral' and not(lo<=a.close<=hi and lo<=z[1].close<=hi):continue
            variants=['IronCondor']+(['IronButterfly'] if score>=90 else []) if bias=='Neutral' else [bias];cand=[]
            for strat in variants:
                for dist in (200,150,100):
                    if strat=='IronButterfly' and dist!=200:continue
                    for width in (100,200):
                        L=legs(strat,a.close,dist,width);credit=price(t,L,True,1);cost=100*len(L)
                        if credit is None or not .2*width<=credit<width:continue
                        n=1 if ((width-credit)*65+cost)<=12500 else 0
                        if n<1 or credit*65-cost<250 or price(t,L,True,n) is None:continue
                        cand.append((credit/width,strat,L,width,credit,n,cost))
            if not cand:logs.append(dict(time=t,score=score,bias=bias,event='no eligible spread'));continue
            _,strat,L,width,credit0,n,cost=max(cand,key=lambda x:x[0]);ft=t+pd.Timedelta(minutes=1);credit=price(ft,L,True,n)
            if ft.strftime("%H:%M") >= "11:45":continue
            if credit is None or not max(.9*credit0,.2*width)<=credit<width or ((width-credit)*65+cost)*n>12500 or (credit*65-cost)<250:
                logs.append(dict(time=t,score=score,bias=bias,event='automatic revalidation failed'));continue
            m=n*50000;floor=-min(.01*m,25000);peak=-cost*n;trigger=None;result=None
            logs.append(dict(time=t,score=score,bias=bias,event='paper entry '+strat))
            for et in pd.date_range(ft+pd.Timedelta(minutes=1),pd.Timestamp(f'{day} 15:30'),freq='min'):
                debit=price(et,L,False,n)
                if debit is None:
                    if et.strftime('%H:%M')>='15:09' and trigger is None:trigger='TimeExit'
                    continue
                pnl=(credit-debit)*65*n-cost*n
                if trigger:
                    result=dict(date=day,strategy=strat,proxy_score=score,entry=ft,exit=et,legs=str(L),lots=n,margin_assumed=m,credit=credit,exit_debit=debit,net_pnl=round(pnl,2),reason=trigger);break
                peak=max(peak,pnl)
                if peak>=.005*m:floor=max(floor,peak-m*(.0015 if peak>=.01*m else .002))
                if pnl<=floor:trigger='TrailingStop' if peak>=.005*m else 'InitialStop'
                elif et.strftime('%H:%M')>='15:09':trigger='TimeExit'
            if result is None:invalid=True;logs.append(dict(time=t,score=score,bias=bias,event='invalid missing exit'));break
            trades.append(result);closed.append(result);next_t=et+pd.Timedelta(minutes=15)
        daily.append(dict(date=day,status='invalid' if invalid else 'proxy replay',trades=len(closed),net_pnl=None if invalid else sum(x['net_pnl'] for x in closed)))
    out.mkdir(parents=True,exist_ok=True)
    for name,rows in [('signals',logs),('trades',trades),('daily',daily),('indicators',ind)]:pd.DataFrame(rows).to_csv(out/(name+'.csv'),index=False)
    print(pd.DataFrame(daily).to_string(index=False));print(pd.DataFrame(trades).to_string(index=False))
if __name__=='__main__':
    p=argparse.ArgumentParser();p.add_argument('data',type=Path);p.add_argument('--out',type=Path,default=Path('results'));a=p.parse_args();d,_=load(a.data);run(d,a.out)
