using System.Data;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Data;

public static class SchemaPatcher
{
    public static void Apply(AppDbContext db)
    {
        if (db.Database.IsSqlite())
        {
            EnsureColumn(db, "Trades", "UserId", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db, "Users", "TgLinkCode", "TEXT NULL");
            EnsureColumn(db, "Users", "TgLinkCodeExpiresAt", "TEXT NULL");
            EnsureColumn(db, "UserSettings", "PrefsJson", "TEXT NULL");
            EnsureColumn(db, "UserSettings", "StrategyJson", "TEXT NULL");
            EnsureColumn(db, "Users", "Role", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db, "Trades", "TradingMode", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db, "Trades", "StopLoss", "TEXT NULL");
            EnsureColumn(db, "Trades", "TakeProfit", "TEXT NULL");
            EnsureColumn(db, "Trades", "InitialRisk", "TEXT NULL");
            EnsureColumn(db, "Trades", "Rank", "TEXT NULL");
            EnsureColumn(db, "Trades", "Confidence", "INTEGER NULL");
            EnsureColumn(db, "UserSettings", "TradingMode", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db, "UserSettings", "IsScannerRunning", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db, "UserSettings", "DemoApiKeyEncrypted", "BLOB NULL");
            EnsureColumn(db, "UserSettings", "DemoApiSecretEncrypted", "BLOB NULL");
            EnsureColumn(db, "UserSettings", "DemoApiEncryptionSalt", "BLOB NULL");
            EnsureColumn(db, "ExchangeExecutions", "TradingMode", "INTEGER NOT NULL DEFAULT 0");
            // однократный перенос старых данных: раньше «не paper» означало реальный счёт
            Exec(db, """
                CREATE TABLE IF NOT EXISTS "PendingOrders" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_PendingOrders" PRIMARY KEY AUTOINCREMENT,
                    "UserId" INTEGER NOT NULL,
                    "Symbol" TEXT NOT NULL,
                    "Side" TEXT NOT NULL,
                    "OrderType" TEXT NOT NULL,
                    "OrderLinkId" TEXT NOT NULL,
                    "ExchangeOrderId" TEXT NULL,
                    "Quantity" TEXT NOT NULL,
                    "Price" TEXT NOT NULL,
                    "CumExecQty" TEXT NOT NULL,
                    "AvgPrice" TEXT NOT NULL,
                    "Status" TEXT NOT NULL,
                    "TradingMode" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_PendingOrders_UserId_OrderLinkId" ON "PendingOrders" ("UserId", "OrderLinkId");
                CREATE INDEX IF NOT EXISTS "IX_PendingOrders_UserId_Status_UpdatedAt" ON "PendingOrders" ("UserId", "Status", "UpdatedAt");
                """);
            Exec(db, """
                CREATE TABLE IF NOT EXISTS "ExchangeExecutions" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_ExchangeExecutions" PRIMARY KEY AUTOINCREMENT,
                    "UserId" INTEGER NOT NULL,
                    "TradingMode" INTEGER NOT NULL DEFAULT 0,
                    "ExecId" TEXT NOT NULL,
                    "OrderId" TEXT NULL,
                    "OrderLinkId" TEXT NULL,
                    "Symbol" TEXT NOT NULL,
                    "Side" TEXT NOT NULL,
                    "Price" TEXT NOT NULL,
                    "Quantity" TEXT NOT NULL,
                    "Fee" TEXT NOT NULL,
                    "ExecType" TEXT NULL,
                    "IsMaker" INTEGER NOT NULL,
                    "ExecutedAt" TEXT NOT NULL,
                    "RecordedAt" TEXT NOT NULL
                );
                DROP INDEX IF EXISTS "IX_ExchangeExecutions_UserId_ExecId";
                DROP INDEX IF EXISTS "IX_ExchangeExecutions_UserId_TradingMode_ExecId";
                CREATE UNIQUE INDEX "IX_ExchangeExecutions_UserId_TradingMode_ExecId" ON "ExchangeExecutions" ("UserId", "TradingMode", "ExecId");
                DROP INDEX IF EXISTS "IX_ExchangeExecutions_UserId_OrderLinkId_ExecutedAt";
                CREATE INDEX "IX_ExchangeExecutions_UserId_TradingMode_OrderLinkId_ExecutedAt" ON "ExchangeExecutions" ("UserId", "TradingMode", "OrderLinkId", "ExecutedAt");
                """);
            Exec(db, """
                CREATE TABLE IF NOT EXISTS "PaymentRequests" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_PaymentRequests" PRIMARY KEY AUTOINCREMENT,
                    "UserId" INTEGER NOT NULL,
                    "PlanName" TEXT NOT NULL,
                    "AmountRUB" TEXT NOT NULL,
                    "PromoCode" TEXT NULL,
                    "Status" TEXT NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "ProcessedAt" TEXT NULL,
                    "ProcessedBy" INTEGER NULL,
                    "SeenByUser" INTEGER NOT NULL DEFAULT 0
                );
                """);
            Exec(db, "UPDATE \"Trades\" SET \"TradingMode\" = 2 WHERE \"IsPaper\" = 0 AND \"TradingMode\" = 0;");
            Exec(db, "UPDATE \"UserSettings\" SET \"TradingMode\" = 2 WHERE \"IsPaperTrading\" = 0 AND \"TradingMode\" = 0;");

            Exec(db, """
                CREATE TABLE IF NOT EXISTS "AuditLogs" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_AuditLogs" PRIMARY KEY AUTOINCREMENT,
                    "ActorUserId" INTEGER NOT NULL,
                    "Action" TEXT NOT NULL,
                    "TargetUserId" INTEGER NULL,
                    "Details" TEXT NOT NULL,
                    "CreatedAt" TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_CreatedAt" ON "AuditLogs" ("CreatedAt");
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_TargetUserId" ON "AuditLogs" ("TargetUserId");
                """);
        }
        else if (db.Database.IsNpgsql())
        {
            Exec(db, """
                CREATE TABLE IF NOT EXISTS "PendingOrders" (
                    "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "UserId" bigint NOT NULL,
                    "Symbol" varchar(20) NOT NULL,
                    "Side" varchar(8) NOT NULL,
                    "OrderType" varchar(12) NOT NULL,
                    "OrderLinkId" varchar(64) NOT NULL,
                    "ExchangeOrderId" varchar(64) NULL,
                    "Quantity" numeric NOT NULL,
                    "Price" numeric NOT NULL,
                    "CumExecQty" numeric NOT NULL,
                    "AvgPrice" numeric NOT NULL,
                    "Status" varchar(24) NOT NULL,
                    "TradingMode" integer NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "UpdatedAt" timestamp with time zone NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_PendingOrders_UserId_OrderLinkId" ON "PendingOrders" ("UserId", "OrderLinkId");
                CREATE INDEX IF NOT EXISTS "IX_PendingOrders_UserId_Status_UpdatedAt" ON "PendingOrders" ("UserId", "Status", "UpdatedAt");
                """);
            Exec(db, """
                CREATE TABLE IF NOT EXISTS "ExchangeExecutions" (
                    "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "UserId" bigint NOT NULL,
                    "TradingMode" integer NOT NULL DEFAULT 0,
                    "ExecId" varchar(64) NOT NULL,
                    "OrderId" varchar(64) NULL,
                    "OrderLinkId" varchar(64) NULL,
                    "Symbol" varchar(20) NOT NULL,
                    "Side" varchar(8) NOT NULL,
                    "Price" numeric NOT NULL,
                    "Quantity" numeric NOT NULL,
                    "Fee" numeric NOT NULL,
                    "ExecType" varchar(24) NULL,
                    "IsMaker" boolean NOT NULL,
                    "ExecutedAt" timestamp with time zone NOT NULL,
                    "RecordedAt" timestamp with time zone NOT NULL
                );
                ALTER TABLE "ExchangeExecutions" ADD COLUMN IF NOT EXISTS "TradingMode" integer NOT NULL DEFAULT 0;
                DROP INDEX IF EXISTS "IX_ExchangeExecutions_UserId_ExecId";
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExchangeExecutions_UserId_TradingMode_ExecId" ON "ExchangeExecutions" ("UserId", "TradingMode", "ExecId");
                DROP INDEX IF EXISTS "IX_ExchangeExecutions_UserId_OrderLinkId_ExecutedAt";
                CREATE INDEX IF NOT EXISTS "IX_ExchangeExecutions_UserId_TradingMode_OrderLinkId_ExecutedAt" ON "ExchangeExecutions" ("UserId", "TradingMode", "OrderLinkId", "ExecutedAt");
                """);
            Exec(db, """
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "UserId" bigint NOT NULL DEFAULT 0;
                ALTER TABLE "Users" ADD COLUMN IF NOT EXISTS "TgLinkCode" text NULL;
                ALTER TABLE "Users" ADD COLUMN IF NOT EXISTS "TgLinkCodeExpiresAt" timestamp with time zone NULL;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "PrefsJson" text NULL;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "StrategyJson" text NULL;
                ALTER TABLE "Users" ADD COLUMN IF NOT EXISTS "Role" integer NOT NULL DEFAULT 0;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "TradingMode" integer NOT NULL DEFAULT 0;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "StopLoss" numeric NULL;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "TakeProfit" numeric NULL;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "InitialRisk" numeric NULL;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "Rank" character varying(8) NULL;
                ALTER TABLE "Trades" ADD COLUMN IF NOT EXISTS "Confidence" integer NULL;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "TradingMode" integer NOT NULL DEFAULT 0;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "IsScannerRunning" boolean NOT NULL DEFAULT FALSE;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "DemoApiKeyEncrypted" bytea NULL;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "DemoApiSecretEncrypted" bytea NULL;
                ALTER TABLE "UserSettings" ADD COLUMN IF NOT EXISTS "DemoApiEncryptionSalt" bytea NULL;
                UPDATE "Trades" SET "TradingMode" = 2 WHERE "IsPaper" = FALSE AND "TradingMode" = 0;
                UPDATE "UserSettings" SET "TradingMode" = 2 WHERE "IsPaperTrading" = FALSE AND "TradingMode" = 0;
                CREATE TABLE IF NOT EXISTS "AuditLogs" (
                    "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "ActorUserId" bigint NOT NULL,
                    "Action" character varying(32) NOT NULL,
                    "TargetUserId" bigint NULL,
                    "Details" character varying(512) NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_CreatedAt" ON "AuditLogs" ("CreatedAt");
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_TargetUserId" ON "AuditLogs" ("TargetUserId");
                CREATE TABLE IF NOT EXISTS "PaymentRequests" (
                    "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "UserId" bigint NOT NULL,
                    "PlanName" character varying(50) NOT NULL,
                    "AmountRUB" numeric NOT NULL,
                    "PromoCode" character varying(64) NULL,
                    "Status" character varying(16) NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "ProcessedAt" timestamp with time zone NULL,
                    "ProcessedBy" bigint NULL,
                    "SeenByUser" boolean NOT NULL DEFAULT FALSE
                );
                CREATE INDEX IF NOT EXISTS "IX_PaymentRequests_UserId" ON "PaymentRequests" ("UserId");
                """);
        }

    }

    private static void Exec(AppDbContext db, string sql)
    {
#pragma warning disable EF1002
        db.Database.ExecuteSqlRaw(sql);
#pragma warning restore EF1002
    }

    private static void EnsureColumn(AppDbContext db, string table, string column, string ddl)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            var tableExists = false;
            var found = false;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    tableExists = true;
                    if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                        found = true;
                }
            }

            if (tableExists && !found)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {ddl}";
                alter.ExecuteNonQuery();
            }
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }
}
