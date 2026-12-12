#!/usr/bin/env python3
"""Static release checks for ApexFutures. Does not replace dotnet build or exchange integration tests."""
from pathlib import Path
import json
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
errors = []
checks = []

def require(condition, message):
    checks.append(message)
    if not condition:
        errors.append(message)

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")

client = read("Exchange/BybitRestClient.cs")
trader = read("Trading/TraderService.cs")
context = read("Data/AppDbContext.cs")
models = read("Data/Models/User.cs")
coordinator = read("Trading/StrategyCoordinator.cs")
strategy_models = read("Strategies/MarketStrategies.cs")
feed = read("Exchange/BybitWebSocketFeed.cs")
terminal = read("Endpoints/TerminalEndpoints.cs")
program = read("Program.cs")

require("GetRecentOrderHistoryAsync" in client and '"/v5/order/history"' in client,
        "Bybit order history endpoint is implemented")
require('"Cancelled,Rejected,Deactivated"' in client,
        "Bybit no-fill terminal statuses are explicitly queried")
require("ReconcileApexOrderSnapshotAsync(order, isActiveSnapshot: true" in trader and
        "ReconcileApexOrderSnapshotAsync(order, isActiveSnapshot: false" in trader,
        "Active and historical order snapshots are both reconciled")
require("PartiallyFilledCanceled" in trader and "IsTerminalOrderStatus" in trader,
        "Partially-filled-then-cancelled status is treated as terminal")
require("x.TradingMode == Mode" in trader and
        "new { x.UserId, x.TradingMode, x.ExecId }" in context,
        "Execution import and uniqueness are scoped by user and trading mode")
require("x.TradingMode == Mode" in trader and "ExchangeExecutions" in trader,
        "Execution ledger reconciliation is mode-scoped")
require("LastTradeAt" in feed and "LastTickerAt" in feed and "LastConnectionError" in feed,
        "WebSocket trade/ticker/connection telemetry is exposed")
require("accountId, TradingMode mode" in strategy_models and
        "$\"{account}::{mode}::{symbol}\"" in strategy_models,
        "Risk-lock keys are isolated by account, mode, and symbol")
require("lastTradeSec" in terminal and "lastTickerSec" in terminal and "wsLastError" in terminal,
        "Authenticated terminal state includes WebSocket freshness telemetry")
require(all(name in strategy_models or name in coordinator for name in
            ["BtcDeviation", "ImpulseReversal", "PostFundingReaction"]),
        "Three primary strategy identifiers remain in the project")
require("TRADING_ENABLED=false" in read("CHANGES.md") and "BYBIT_TESTNET=true" in read("CHANGES.md"),
        "Release notes retain safe trading defaults")
try:
    settings = json.loads(read("appsettings.json"))
    require(str(settings.get("TRADING_ENABLED", "true")).lower() == "false",
            "appsettings trading default is disabled")
    require(str(settings.get("BYBIT_TESTNET", "false")).lower() == "true",
            "appsettings defaults to Bybit TESTNET")
except Exception as exc:
    errors.append(f"appsettings.json parses: {exc}")

node = subprocess.run(["node", "--version"], capture_output=True, text=True)
if node.returncode == 0:
    for js in sorted((ROOT / "wwwroot").glob("*.js")):
        result = subprocess.run(["node", "--check", str(js)], capture_output=True, text=True)
        require(result.returncode == 0, f"JavaScript syntax: {js.name}")
else:
    print("SKIP: Node.js unavailable; JavaScript syntax checks not run")

print(f"Checks: {len(checks)}")
for item in checks:
    print(("FAIL " if item in errors else "PASS ") + item)
if errors:
    print(f"FAILED: {len(errors)}")
    sys.exit(1)
print("Static validation passed. C# compilation and Bybit integration still require .NET SDK and TESTNET credentials.")
