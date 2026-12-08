# Nifty historical replay — V7.1 research companion

Requested evaluation: 2024-12-01 through 2026-11-30 (24 complete months). Available source: nine user-provided Parquet files from 2026-09-15 through 2026-09-17 (508,011 raw rows). No other historical files were downloaded. Kite does not expose expired option histories: https://support.zerodha.com/category/trading-and-markets/charts-and-orders/charts/articles/historical-data-for-expired-f-o-contract . The container could not resolve the external dataset host. Public datasets located are unverified and may not cover the requested end date.

## Executed reduced replay
`python replay_v71_sample.py <folder-with-original-parquets> --out results_v71_sample`

- 15 Sep: skipped (expiry). 16 Sep: one iron condor, -699.00. 17 Sep: one iron condor, -643.75. Combined -1,342.75; two losses; neither result establishes an edge.
- One lot (65 units, as provided for the sample), assumed margin ₹50,000 per lot, 0.5 points per leg per fill, ₹100 assumed round-trip costs per leg. Stop min(1% margin, ₹25,000) = ₹500 trigger; actual modelled exits exceed the trigger due to next-bar simulation. Trail activation 0.5% of margin, distance 0.2 percentage points / 0.15 above 1%. Signals on completed bars, next available scheduled minute for entry, no manual approval. Exit checks on minute closes and next minute fills, not real-time depth.
- Reduced proxy confidence from option-implied forward only. No actual spot/futures/VIX, bid/ask, historical basket margins or event data. The reduced replay still has its own fixed-strike candidate generation and is NOT a backtest of the C# Quant.Analyse model. Its scores are not comparable to live V7.1 scores. Results are not a two-year validation.

## Two-year data requirement
Need fixed contract identity (expiry/strike/right), timestamped option prices and volume, OI, historical lot sizes, index/futures minute bars, VIX and preferably bid/ask plus margin assumptions and event calendar. Inspect coverage and licence before use. Potential public data source: https://huggingface.co/datasets/rissin/nse-options-intraday (advertised history only into 2026; exact files/coverage not verified). Vendor with stated coverage: https://optionsdata.shop/guides/nifty-options-historical-data-parquet (paid archive; no purchase made). Do not treat daily EOD series or theoretical premiums as actual historical intraday option prices. 

For full V7.1 historical testing, implement a chronological historical feed adapter for the same C# analysis, risk and exit logic, reconstruct fixed-contract quotes using explicitly documented execution assumptions, validate historical lot sizes and actual expiry calendar, then run train/validation/untouched test partitions. Do not tune thresholds against the three-day sample or use 3–5% as evidence of performance.
