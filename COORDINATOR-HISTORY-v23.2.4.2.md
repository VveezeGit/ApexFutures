# Coordinator history restoration — v23.2.4.2

- Added a bounded, thread-safe in-memory coordinator history (up to 200 events).
- The authenticated `/api/state` response now includes the latest 100 coordinator events.
- The strategy modules panel displays detected, rejected, and blocked coordinator signals with timestamp, strategy, symbol, side, and reason.
- The history is process-local and is reset on application restart; durable database history is not claimed in this patch.
- This patch does not enable any strategy, alter execution routing, or change trading defaults. Additional strategies remain signal-only and cannot place orders.
- JavaScript syntax and repository static validation were run. .NET restore/build/test and Bybit Demo were not run because the .NET SDK is unavailable in the build environment.
