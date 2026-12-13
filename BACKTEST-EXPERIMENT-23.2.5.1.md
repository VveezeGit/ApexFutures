# Experimental backtest changes — 23.2.5.1

These changes are restricted to the historical-candle backtest and parameter sweep. They do not alter live signal detectors, order placement, risk sizing, or enable any strategy in LIVE.

## Changes

- The three candle-based strategy backtest results now share a portfolio cap of at most three distinct symbols for the same 15-minute signal timestamp. If several strategies signal on one symbol at that timestamp, the configured strategy priority wins; ties are resolved deterministically by strategy key and symbol. Selection never uses realized PnL.
- Parameter sweep now applies the same deterministic three-symbol cluster cap before scoring candidates.
- Sweep compares both impulse continuation and impulse-reversal confirmation, and tests stronger volume multipliers for impulse and range breakout.
- Sweep tests stops at 0.6%, 1.0%, and 1.5%, plus the existing trend-filter variants and funding thresholds 0.01%, 0.05%, and 0.1%.
- Candidate ranking is based on Train expectancy only. Test is a holdout acceptance gate: at least the strategy's minimum trade count, positive expectancy, and PF >= 1.1. The Test period is not used as the optimization score.
- The allowed minimum funding threshold was lowered to 0.01% so the requested sweep value is representable. Existing preset values and saved user values are not automatically changed.

## Boundaries and limitations

- The cluster cap applies to candle-based strategies at identical 15-minute timestamps. BTC/Z-Score has its own existing portfolio rules; there is not yet a unified cross-model portfolio scheduler.
- The candle model is still approximate and is not equivalent to the live trade-stream detectors. These results must not be copied to LIVE without replay and Demo validation.
- Funding reaction still requires the existing 0.2% post-funding price move; only the funding-rate threshold is swept.
- No profitable result is claimed. A sweep row is only a candidate for further validation.
- C# compilation, full Bybit data execution, and Demo order lifecycle tests were not run in this environment.
