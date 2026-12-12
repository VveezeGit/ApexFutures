# ApexFutures — TESTNET readiness and regression checklist

This checklist is deliberately not marked as passed by static source inspection. Run it against a dedicated Bybit Demo account with minimal permissions and no withdrawal access.

## A. Restart and connectivity recovery
- [ ] Start with an open position and an active Apex order; restart the service.
- [ ] Confirm the session restores only the matching user and trading mode.
- [ ] Disconnect network access temporarily; confirm reconnect backoff and telemetry.
- [ ] Restore network access; confirm ticker and trade freshness ages recover.
- [ ] Confirm a stale WebSocket connection is visible even if the socket reports connected.
- [ ] Confirm no duplicate order is submitted during reconnect/recovery.

## B. Order and execution ledger
- [ ] New order with no fills, then cancel.
- [ ] Partial fill, then cancel; verify `CumExecQty` and weighted average price.
- [ ] Full fill; verify terminal status remains `Filled`.
- [ ] Reject order; verify reason/status remains visible in local ledger.
- [ ] Repeat reconciliation several times; verify no duplicate execution rows.
- [ ] Restart between execution import and aggregate update; verify aggregate rebuilds.
- [ ] Confirm order history unavailable does not get interpreted as an empty authoritative snapshot.
- [ ] Confirm older-than-seven-day history limitations are reported, not silently treated as complete.

## C. User and environment isolation
- [ ] Use two distinct users with separate Demo keys and confirm no cross-account positions/orders.
- [ ] Use Paper and Demo for the same user; confirm ledger queries and unique execution IDs remain isolated by `TradingMode`.
- [ ] If Live credentials exist, verify Live and Demo clients cannot be interchanged.
- [ ] Confirm changing a mode does not silently transfer open positions or pending orders.
- [ ] Confirm API key refresh atomically swaps the client and does not interrupt an existing reconciliation.

## D. Risk controls
- [ ] Verify per-trade risk and quantity rounding against Bybit instrument filters.
- [ ] Verify daily loss lock at, below, and above its configured threshold.
- [ ] Verify repeated signals cannot bypass a per-symbol position/order guard.
- [ ] Verify max open positions and subscription limits.
- [ ] Verify risk lock release on order rejection, cancellation, full close, and exception paths.
- [ ] Verify existing positions continue to be managed when new entries are disabled.

## E. Strategy regression
- [ ] «Отклонение относительно BTC»: replay historical candles and confirm signal direction, filters, stop and target.
- [ ] «Импульсный разворот»: replay trade/ticker sequences; verify cooldown and duplicate suppression.
- [ ] «Постфандинговая реакция»: verify server clock sync, funding timestamp window, and one-signal-per-event behavior.
- [ ] Compare all three strategies on out-of-sample data; do not promote based on in-sample performance alone.
- [ ] Require at least 100 trades and inspect confidence intervals before making profitability claims.

## F. Release gates
- [ ] `dotnet restore`
- [ ] `dotnet build -c Release`
- [ ] Unit and integration tests
- [ ] At least 24 hours of Demo soak test with logs retained
- [ ] No unresolved position/order/ledger mismatches
- [ ] Explicit human approval before enabling Live

## Safety boundary
Static validation does not prove profitability, execution correctness, or readiness for Live. This release does not enable Live trading and does not submit or cancel exchange orders during reconciliation.
