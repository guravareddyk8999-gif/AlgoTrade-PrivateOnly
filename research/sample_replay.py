"""Exploratory reduced-rule replay of supplied options-only sample; not full V6 strategy."""
import argparse, json, math
from pathlib import Path
import pandas as pd
import numpy as np

def load(folder):
    frames=[]; audit=[]
    for path in sorted(folder.glob('NIFTY_OPT_1min_*.parquet')):
        try: d=pd.read_parquet(path)
        except ImportError:
            from sample_parquet_reader import read
            d=read(str(path))
        audit.append(dict(file=path.name,rows=len(d),zero_volume=int((d.volume==0).sum()),oi_not_lot_multiple=int((d.open_interest%65!=0).sum()),outside_regular_session=int((d.datetime.dt.time>=pd.Timestamp('15:30').time()).sum())))
        frames.append(d)
    if not frames: raise ValueError('No sample files found')
    d=pd.concat(frames,ignore_index=True)
    keys=['datetime','expiry_date','right','strike_price']
    if d.duplicated(keys).any() or d.isna().any().any(): raise ValueError('Duplicate or missing observations')
    if ((d.high<d[['open','close','low']].max(axis=1))|(d.low>d[['open','close','high']].min(axis=1))).any(): raise ValueError('Invalid OHLC')
    # Assume naive timestamps are IST bar start. Restrict to regular session and shift to availability.
    d=d[d.datetime.dt.strftime('%H:%M').between('09:15','15:29')].copy()
    d['datetime']+=pd.Timedelta(minutes=1)
    d['expiry']=pd.to_datetime(d.expiry_date,format='%d-%b-%Y').dt.date
    return d,audit

def proxy(d):
    p=d.pivot(index=['datetime','strike_price'],columns='right',values=['close','volume']).dropna()
    p=p[(p[('volume','Call')]>0)&(p[('volume','Put')]>0)].copy()
    p['diff']=(p[('close','Call')]-p[('close','Put')]).abs()
    p['f']=p.index.get_level_values('strike_price')+p[('close','Call')]-p[('close','Put')]
    return p.sort_values('diff',kind='stable').groupby(level=0).head(5).groupby(level=0)['f'].median().sort_index()

def run(d,margin_per_lot=50000,slippage=.5,cost_per_lot=100,distance=200):
    days=[];trades=[];journal=[]
    for day,g in d.groupby(d.datetime.dt.date):
        base=dict(date=str(day),margin_per_lot=margin_per_lot,slippage=slippage,distance=distance)
        # Entire Nifty expiry day skipped; Sensex unavailable.
        if day in set(g.expiry):
            days.append(dict(**base,status='Skipped: Nifty expiry day',pnl=0));continue
        expiry=min(g.expiry);g=g[g.expiry==expiry];f=proxy(g)
        opening=f.between_time('09:16','09:45');hi=float(opening.max());lo=float(opening.min())
        if len(opening)!=30:
            days.append(dict(**base,status='Skipped: incomplete proxy opening range',pnl=0));continue
        # exact 5 minute close stamps only; no later bar or full-day statistics used.
        c=f[(f.index.minute%5)==0].between_time('09:45','11:45')
        quote=g.set_index(['datetime','right','strike_price']).sort_index()
        def get(t,r,k):
            try:return quote.loc[(t,r,k)]
            except KeyError:return None
        def price(t,legs,enter,qty=65):
            v=0
            for r,k,s in legs:
                q=get(t,r,k)
                if q is None or q.volume<qty:return None
                sell=(s=='SELL')==enter
                px=max(0,float(q.close)-slippage) if sell else float(q.close)+slippage
                v+=px if sell else -px
            return v if enter else -v
        pos=None;status='No qualifying directional breakout';previous=None
        for t,x in c.items():
            if t.strftime('%H:%M')=='09:45':previous=(t,x);continue
            bias='BullPut' if x>hi and previous and previous[1]>hi else 'BearCall' if x<lo and previous and previous[1]<lo else None
            if previous and (t-previous[0]).total_seconds()!=300:bias=None
            previous=(t,x)
            if not bias:continue
            if t.strftime('%H:%M')>='11:44':break
            status='Signal but no eligible spread';r='Put' if bias=='BullPut' else 'Call'
            short=math.floor((x-distance)/50)*50 if r=='Put' else math.ceil((x+distance)/50)*50
            long=short-100 if r=='Put' else short+100
            legs=[(r,long,'BUY'),(r,short,'SELL')];credit0=price(t,legs,True)
            fill=t+pd.Timedelta(minutes=1);credit=price(fill,legs,True)
            if credit0 is None or credit is None or not 20<=credit<100 or credit<.9*credit0:
                journal.append(dict(**base,time=str(t),event='reject',reason=('Missing volume/price' if credit0 is None or credit is None else 'Credit below 20% of width' if credit<20 else 'Invalid credit' if credit>=100 else 'Credit deterioration >10%'),strategy=bias,short_strike=short,hedge_strike=long,signal_credit=credit0,fill_credit=credit));continue
            # 50% allocation proxy, not confidence-based; score is unavailable.
            stop_lot=.01*margin_per_lot;worst_lot=(100-credit)*65+cost_per_lot
            lots=min(int(1250000//margin_per_lot),int(3750//stop_lot),int(12500//worst_lot))
            if lots<1 or credit*65-cost_per_lot<.005*margin_per_lot or price(fill,legs,True,65*lots) is None:
                journal.append(dict(**base,time=str(t),event='reject',reason='Risk, reward or liquidity gate'));continue
            pos=dict(**base,strategy=bias,expiry=str(expiry),signal_time=str(t),entry_time=str(fill),forward_proxy=round(float(x),2),opening_low=lo,opening_high=hi,short_strike=short,hedge_strike=long,lots=lots,quantity=65*lots,credit=round(credit,2),margin=margin_per_lot*lots,initial_stop=stop_lot*lots,max_expiry_loss=round(worst_lot*lots,2));break
        if pos is None:days.append(dict(**base,status=status,pnl=0,opening_low=lo,opening_high=hi));continue
        qty=pos['quantity'];margin=pos['margin'];floor=-pos['initial_stop'];initial_mark=(credit-price(fill,legs,False,qty))*qty-cost_per_lot*lots;peak=initial_mark;worst=min(0,initial_mark);trailing=False;trigger=(fill,'InitialStop') if initial_mark<=floor else None;exit_found=False
        # Trigger on completed bars, fill next available minute close with volume; no same-bar fills.
        for t in pd.date_range(fill+pd.Timedelta(minutes=1),pd.Timestamp(f'{day} 15:30'),freq='min'):
            debit=price(t,legs,False,qty)
            if debit is None:
                journal.append(dict(**base,time=str(t),event='missing_exit_quote',reason='Missing or insufficient traded volume'))
                if t.strftime('%H:%M')>='15:09' and trigger is None:trigger=(t,'TimeExit')
                continue
            pnl=(credit-debit)*qty-cost_per_lot*lots
            worst=min(worst,pnl)
            if trigger is not None:
                rec=dict(**pos,trigger_time=str(trigger[0]),exit_time=str(t),reason=trigger[1],exit_debit=round(debit,2),net_pnl=round(pnl,2),peak_pnl=round(peak,2),worst_observed_pnl=round(worst,2),return_on_assumed_margin_pct=round(100*pnl/margin,4),exit_threshold=round(floor,2));trades.append(rec);days.append(dict(**base,status=trigger[1],pnl=round(pnl,2)));exit_found=True;break
            peak=max(peak,pnl)
            if peak>=.005*margin:
                trailing=True;gap=.0015 if peak>=.01*margin else .002;floor=max(floor,peak-margin*gap)
            if pnl<=floor:trigger=(t,'TrailingStop' if trailing else 'InitialStop')
            elif t.strftime('%H:%M')>='15:09':trigger=(t,'TimeExit')
        if not exit_found:days.append(dict(**base,status='INVALID: no executable exit proxy',pnl=None))
    return days,trades,journal

def main():
    p=argparse.ArgumentParser();p.add_argument('data',type=Path);p.add_argument('--out',type=Path,default=Path('results'));a=p.parse_args();a.out.mkdir(parents=True,exist_ok=True)
    d,audit=load(a.data);pd.DataFrame(audit).to_csv(a.out/'data_audit.csv',index=False)
    ds=[];ts=[];js=[];s=[]
    for distance in (200,150,100):
      for m in (25000,50000,100000):
        for slip in (.5,1.,2.):
            days,trades,j=run(d,m,slip,distance=distance);ds+=days;ts+=trades;js+=j
            s.append(dict(distance=distance,margin_per_lot=m,slippage=slip,trades=len(trades),net_pnl=round(sum(t['net_pnl'] for t in trades),2),invalid_days=sum(x['pnl'] is None for x in days)))
    pd.DataFrame(ds).to_csv(a.out/'daily.csv',index=False);pd.DataFrame(ts).to_csv(a.out/'trades.csv',index=False);pd.DataFrame(js).to_csv(a.out/'journal.csv',index=False);pd.DataFrame(s).to_csv(a.out/'sensitivity.csv',index=False)
    print(pd.DataFrame(s).to_string(index=False));print(pd.DataFrame([t for t in ts if t['margin_per_lot']==50000 and t['slippage']==.5]).to_string(index=False))
if __name__=='__main__':main()
