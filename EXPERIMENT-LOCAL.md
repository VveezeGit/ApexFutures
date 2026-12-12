# Local experiment configuration

This archive is an isolated experiment copy. It is intentionally configured for development:

- `DEV_FREE_ACCESS=true` unlocks local strategy/backtest controls for test accounts.
- `TRADING_ENABLED=true` allows selecting PAPER / DEMO / LIVE modes.
- `BYBIT_TESTNET=true` keeps the LIVE-labelled connection on Bybit TESTNET; no mainnet orders are enabled by this configuration.
- DEMO still requires the account's Bybit Demo API credentials; LIVE-labelled TESTNET mode requires Bybit TESTNET credentials.
- All four strategy modules default to enabled for a user in this experiment copy. Per-user on/off switches are exposed through `/api/strategies`; the shared market-data detectors run when at least one user has enabled them. Detector counters/history are shared process-wide.
- The three additional detectors generate and record signals only. They are **not** connected to an account-scoped order execution lifecycle. The existing BTC-deviation scanner is the only module marked as execution-enabled. Preset/parameter values are saved by the settings API, but the additional detectors still use server-level thresholds from `appsettings.json`; per-user parameter application is not complete.
- Backtest uses public Bybit candle history and does not require exchange API keys, but does require outbound network access to Bybit.

Before starting, supply secrets through environment variables (do not commit them):
- `JWT_SECRET`: at least 32 characters.
- `MASTER_KEY`: encryption key for stored exchange credentials.
- Database connection settings as required by the deployment.
- Bybit API keys only if testing DEMO or LIVE-labelled TESTNET order placement.

To test real mainnet LIVE trading, change `BYBIT_TESTNET` to `false` only after independently reviewing the order lifecycle, risk limits, credentials, and deployment. This experiment archive does not enable mainnet by default.
