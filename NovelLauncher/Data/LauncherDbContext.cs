using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

namespace NovelLauncher.Data;

public class LauncherDbContext : DbContext
{
    /// <summary>Путь к файлу БД: рядом с exe приложения (portable).</summary>
    public static string DatabasePath => PathHelper.DatabasePath;

    public DbSet<Game> Games => Set<Game>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<LaunchTarget> LaunchTargets => Set<LaunchTarget>();

    public LauncherDbContext()
    {
    }

    public LauncherDbContext(DbContextOptions<LauncherDbContext> options)
        : base(options)
    {
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                DefaultTimeout = 5,
            }.ToString();
            optionsBuilder.UseSqlite(connectionString);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Game>(entity =>
        {
            entity.HasKey(g => g.Id);
            entity.Property(g => g.Title).IsRequired();

            // Enum-ы храним строками — БД остаётся читаемой.
            entity.Property(g => g.EngineType).HasConversion<string>();
            entity.Property(g => g.Status).HasConversion<string>();
            entity.Property(g => g.DevStatus).HasConversion<string>();
            entity.Property(g => g.Rating).HasConversion<string>();

            // Многие-ко-многим Game <-> Tag через явно названную join-таблицу.
            entity.HasMany(g => g.Tags)
                  .WithMany(t => t.Games)
                  .UsingEntity(j => j.ToTable("GameTags"));
        });

        modelBuilder.Entity<Tag>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Name).IsRequired().UseCollation("NOCASE");
            entity.HasIndex(t => t.Name).IsUnique();
        });

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.HasKey(s => s.Key);
        });

        modelBuilder.Entity<LaunchTarget>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.HasOne(t => t.Game)
                  .WithMany(g => g.LaunchTargets)
                  .HasForeignKey(t => t.GameId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }

    /// <summary>Создаёт каталог для БД и саму БД, если её ещё нет.</summary>
    public static void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var db = new LauncherDbContext();
        db.Database.EnsureCreated();

        // Мини-миграции для баз, созданных ранними версиями схемы.
        EnsureColumn(db, "Games", "AddedAt", "TEXT");
        EnsureColumn(db, "Games", "Genres", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(db, "Games", "Version", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(db, "Games", "CardPath", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(db, "Games", "DevStatus", "TEXT NOT NULL DEFAULT 'Finished'");
        EnsureColumn(db, "Games", "SizeBytes", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Games", "Rating", "TEXT NOT NULL DEFAULT 'None'");

        // Таблица вариантов запуска — для баз, созданных до её появления.
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "LaunchTargets" (
                "Id" INTEGER PRIMARY KEY AUTOINCREMENT,
                "GameId" INTEGER NOT NULL,
                "Label" TEXT NOT NULL DEFAULT '',
                "Path" TEXT NOT NULL DEFAULT '',
                CONSTRAINT "FK_LaunchTargets_Games_GameId"
                    FOREIGN KEY ("GameId") REFERENCES "Games"("Id") ON DELETE CASCADE
            );
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS "IX_LaunchTargets_GameId" ON "LaunchTargets" ("GameId");
            """);

        // WAL-режим: чтение и запись не блокируют друг друга при минутных чекпоинтах.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
    }

    /// <summary>Добавляет колонку в таблицу, если её ещё нет.</summary>
    private static void EnsureColumn(LauncherDbContext db, string table, string column, string type)
    {
        var connection = db.Database.GetDbConnection();
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen) connection.Open();
        try
        {
            using var check = connection.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
            if (Convert.ToInt64(check.ExecuteScalar()) > 0) return;

            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
            alter.ExecuteNonQuery();
        }
        finally
        {
            if (!wasOpen) connection.Close();
        }
    }
}
