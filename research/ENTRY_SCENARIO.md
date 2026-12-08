# Intraday paper entry scenario for evaluation

This is a research specification for NIFTY and SENSEX. Its target is 70% correct calls on unseen sessions. The automatic paper engine currently uses the rules in `api/ResearchSignals.cs`.

## Evidence available today

The uploaded historical report covers December 2024 through November 2026. Its spot-only NIFTY model evaluated the first signal in each complete session using the index level at 15:10 IST. Bullish and bearish calls required a move in the called direction. Neutral calls required the final index level to be within one signal-time ATR of entry. Of 491 complete sessions, 71 produced no call.

| Call | Correct / issued | Hit rate |
| --- | ---: | ---: |
| Bullish | 80 / 150 | 53.3% |
| Bearish | 84 / 147 | 57.1% |
| Neutral | 25 / 123 | 20.3% |
| All | 189 / 420 | 45.0% |
| Bullish or bearish with score at least 80 | 158 / 284 | 55.6% |

The later twelve months returned 92 correct calls out of 201. This historical report contains no option trades. The uploaded price series can test price-based hypotheses. A replay of participation, option depth, OI changes or analyst forecasts requires timestamped archives of those inputs.

## Proposed entry decision

Evaluate at the close of each five-minute bar during the existing entry window. Use completed fifteen-minute bars for context. Record the index, direction, setup, reference price, invalidation level, timestamps, evidence for and against, and reason for issuing or skipping a signal. Count a setup once until it expires or is invalidated. Record issued signals even when the engine cannot find a tradable spread.

| View | Setup to test | Independent support | Invalidation |
| --- | --- | --- | --- |
| Bullish | Two completed 15-minute bars show a higher high and higher low. A five-minute close breaks the opening-range high. A subsequent five-minute bar retests that level and closes back above it. | Futures hold above session VWAP. The large-cap participation sample shows advancing stocks across sectors. | A five-minute close back below the retest low before entry cancels the setup. |
| Bearish | Two completed 15-minute bars show a lower high and lower low. A five-minute close breaks the opening-range low. A subsequent five-minute bar retests that level and closes back below it. | Futures hold below session VWAP. Declining stocks span sectors in the participation sample. | A five-minute close back above the retest high before entry cancels the setup. |
| Neutral | Price rejects both sides of the opening range and returns through futures VWAP. Five-minute ranges contract relative to the opening period. | Sector participation is mixed and options evidence shows no fresh directional expansion. | A close outside the range with expanding participation cancels the range thesis. |

The first research variant requires the retest within the next three completed bars. A bullish retest touches or crosses the broken level with its low and closes above it. A bearish retest touches or crosses the level with its high and closes below it. Use the first quote after the confirming close for simulated entry. Measure how often the retest requirement misses sustained moves. An untested setup can generate a shadow signal for evaluation.

Use EMA, RSI and ADX as descriptions of trend and momentum. They share price inputs. Measure the incremental contribution of futures VWAP, same-clock relative volume, breadth and OI separately. Use actual futures volume for volume studies. Record VIX and IV at the time of the signal so results can be compared by volatility regime.

## Analyst views

Record the original publication and first available timestamp, source, instrument, horizon, directional view and stated invalidation. A pre-open NIFTY intraday view can be compared with a NIFTY intraday setup. A weekly outlook belongs in a different record. Deduplicate syndicated opinions and retain revisions with their own timestamps. Unavailable commentary is missing evidence. Start by logging agreement and disagreement, then compare held-out outcomes with and without analyst input before assigning it any entry influence.

## Measuring the target

Freeze the prediction horizon, neutral band, rules, and outcome definitions before evaluating later sessions. Report signal accuracy and profitable paper spreads separately. For spread profitability, use executable bid/ask marks and explicit fee and slippage assumptions. Track premature stop-outs even on days where the final market call was right.

Use chronological training and evaluation windows, with whole trading sessions kept together. Keep a final prospective period untouched by rule selection. Compare each view against simple predeclared baselines at the same timestamps, including continuation of the opening move and the unconditional rate of finishing inside the neutral band. Report correct / issued, signals per session, abstentions, uncertainty, net expectancy and drawdown by index and setup. Repeated overlapping observations from one day should be grouped by session when estimating uncertainty.

Treat a measured 70% as provisional when the sample is small. Report the interval alongside the result. Keep unverified setups in shadow evaluation until their sample, precision and coverage support promotion to automatic paper entry. Arming, fresh executable depth, spreads, margin, exposure, daily loss and exit rules remain prerequisites for simulated execution.

### First replay of the proposed directional setup

Run `python research/replay_directional_retest.py PATH_TO_BACKTESTING_FOLDER` on the archived NIFTY minute bars. This isolates the price and retest rule, takes the first qualifying direction per complete regular session, enters at the next minute open, and labels the direction using the 15:10 open. Futures, breadth, analyst views, expiry exclusions and spread execution are outside this price-only experiment.

| NIFTY period | Sessions | Bullish correct / issued | Bearish correct / issued | Combined |
| --- | ---: | ---: | ---: | ---: |
| Dec 2024–Nov 2025 | 246 | 35 / 62 | 28 / 55 | 63 / 117 (53.8%) |
| Dec 2025–Nov 2026 | 245 | 24 / 57 | 32 / 58 | 56 / 115 (48.7%) |

The price setup alone falls below the 70% target. Additional evidence needs its own timestamped comparison before any improvement can be attributed to it.
