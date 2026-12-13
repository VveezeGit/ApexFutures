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
project = read("ApexFutures.csproj")
desk_css = read("wwwroot/apex-desk.css")

require("<Version>23.2.4.5</Version>" in project and
        "<AssemblyVersion>23.2.4.5</AssemblyVersion>" in project and
        "<FileVersion>23.2.4.5</FileVersion>" in project,
        "Project/package/assembly versions agree on 23.2.4.5")
require("--bg:" not in desk_css and "--bg2:" not in desk_css and
        "--card:" not in desk_css and "--acc:" not in desk_css and
        "ui-kernel.js is the single owner" in desk_css,
        "Selectable theme tokens have one CSS/JS owner; visual layer does not reset palette")
require('apex-desk.css?v=15.1' in read("wwwroot/index.html"),
        "Theme stylesheet cache-buster updated")

require("GetRecentOrderHistoryAsync" in client and '"/v5/order/history"' in client,
        "Bybit order history endpoint is implemented")
require("maxBars = Math.Clamp(maxBars, 0, 30_000)" in client and "if (maxBars == 0) return [];" in client,
        "Paged candle history respects zero and the configured maximum request size")
require("var pageLimit = Math.Min(PageSize, remaining);" in client and "limit={pageLimit}" in client,
        "Paged candle history requests only the remaining number of bars")
require("ct.ThrowIfCancellationRequested();" in client,
        "Paged candle history does not silently return partial data after cancellation")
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
signal_gate = read("Trading/StrategySignalGate.cs")
require("MaxSignalAge" in signal_gate and "MaxFutureSkew" in signal_gate,
        "Strategy signal gate rejects stale and future-dated signals")
require("DuplicateWindow" in signal_gate and "opposite-side signal conflict" in signal_gate,
        "Strategy signal gate deduplicates and blocks short-window direction conflicts")
coordinator = read("Trading/StrategyCoordinator.cs")
require("var targets = strategySettings.Snapshot()" in coordinator and
        "await traders.GetAsync(target.Key" in coordinator and
        "ExecuteStrategySignalAsync(userSignal, target.Value, strategyKey" in coordinator,
        "Coordinator dispatches enabled strategy signals through each user's account and order lifecycle")
require("_signalGate.TryAccept(signal, nowUtc" in coordinator,
        "Coordinator applies market-level signal hygiene before routing")
require("lastTradeSec" in terminal and "lastTickerSec" in terminal and "wsLastError" in terminal,
        "Authenticated terminal state includes WebSocket freshness telemetry")
require("app.MapStrategyEndpoints();" in program and "AddSingleton<StrategySettingsService>()" in program,
        "Strategy API endpoints and settings service are registered")
require("settings.IsEnabledForAnyUser(StrategyProfiles.Impulse)" in strategy_models and
        "settings.IsEnabledForAnyUser(StrategyProfiles.Funding)" in strategy_models and
        "settings.IsEnabledForAnyUser(StrategyProfiles.Range)" in strategy_models,
        "Strategy detector enable switches are wired to per-user settings")

require(all(name in strategy_models or name in coordinator for name in
            ["BtcDeviation", "ImpulseReversal", "PostFundingReaction"]),
        "Three primary strategy identifiers remain in the project")
require("BYBIT_TESTNET=true" in read("CHANGES.md"),
        "Release notes retain TESTNET as the exchange network")
try:
    settings = json.loads(read("appsettings.json"))
    require(str(settings.get("TRADING_ENABLED", "false")).lower() == "true",
            "experimental copy enables exchange-mode switching")
    require(str(settings.get("DEV_FREE_ACCESS", "false")).lower() == "true",
            "experimental copy grants local dev access")
    require(all(settings.get("Strategies", {}).get(k) is True for k in
                ["ImpulseReversalEnabled", "PostFundingReactionEnabled", "RangeExpansionEnabled"]),
            "experimental strategy detectors are enabled")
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

# Lightweight structural checks; these are not a browser rendering or accessibility test.
from html.parser import HTMLParser
class HtmlStructureParser(HTMLParser):
    VOID = {"area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"}
    def __init__(self):
        super().__init__()
        self.stack = []
        self.errors = []
    def handle_starttag(self, tag, attrs):
        if tag not in self.VOID:
            self.stack.append((tag, self.getpos()[0]))
    def handle_endtag(self, tag):
        if tag in self.VOID:
            return
        if self.stack and self.stack[-1][0] == tag:
            self.stack.pop()
        else:
            self.errors.append(f"unexpected/mismatched closing tag </{tag}> at line {self.getpos()[0]}")

html_parser = HtmlStructureParser()
html_parser.feed(read("wwwroot/index.html"))
html_parser.close()
require(not html_parser.errors and not html_parser.stack,
        "HTML tag nesting is structurally balanced (not a browser conformance test)")
for css_file in sorted((ROOT / "wwwroot").glob("*.css")):
    css_text = css_file.read_text(encoding="utf-8-sig")
    require(css_text.count("{") == css_text.count("}"),
            f"CSS braces balanced: {css_file.name}")

print(f"Checks: {len(checks)}")
for item in checks:
    print(("FAIL " if item in errors else "PASS ") + item)
if errors:
    print(f"FAILED: {len(errors)}")
    sys.exit(1)
print("Static validation passed. C# compilation and Bybit integration still require .NET SDK and TESTNET credentials.")
