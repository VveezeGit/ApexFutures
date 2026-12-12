# Strategy module execution wiring

The three market-data modules (Impulse Reversal, Post-Funding Reaction, Range Expansion) now fan accepted signals out to each user whose corresponding strategy is enabled. Each signal is routed through that user's `TraderService` session and selected trading mode, then through the existing instrument-spec sizing, daily trade reservation, margin check, durable pending-order intent, Bybit order placement, fill reconciliation, position persistence, and normal position-management lifecycle.

Execution guards:
- Per-user strategy enable flag and emergency `StopNewEntries` are checked before entry.
- PAPER entries honor the `PaperTrade` switch.
- DEMO/LIVE entries require the corresponding configured exchange client; missing credentials cause the existing session mode fallback to PAPER and are not bypassed.
- Per-user/mode/symbol locks prevent duplicate concurrent entry; a per-session entry gate enforces the open-position cap across symbols.
- Market orders without a confirmed exchange fill do not create a local position record.
- Take-profit and stop-loss percentages are taken from the user's strategy parameters where those parameters exist.

The shared market-data detector thresholds (impulse, volume, funding, compression/breakout filters) remain deployment-level options in `appsettings.json`; the current detector architecture is singleton/shared, so those thresholds are not independently evaluated per user. User-specific TP/SL values are applied at execution time.

`LIVE` follows the application's existing Bybit client configuration. With `BYBIT_TESTNET=true`, the Live-labelled client still targets testnet; set it to `false` only when intentionally configuring a real exchange environment and credentials. This code does not submit orders during build or validation.
