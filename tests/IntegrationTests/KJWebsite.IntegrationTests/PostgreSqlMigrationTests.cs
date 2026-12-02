using AuthIdentityService.Data;
using CtaSubmissionService.Data;
using CtaSubmissionService.Data.Entities;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReportingService.Data;

namespace KJWebsite.IntegrationTests;

public sealed class PostgreSqlMigrationTests
{
    [RequiresPostgresFact]
    public async Task AuthMigrationCreatesOnlyAuthSchemaTables()
    {
        TestPostgres.EnsureDatabaseExists("auth_test");
        var connectionString = TestPostgres.ConnectionStringFor("auth_test");
        using var factory = new PostgresAuthApiFactory(connectionString);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();

        db.Database.GetAppliedMigrations().Should().HaveCount(8).And.Contain(m => m.Contains("AddAuditLog")).And.Contain(m => m.Contains("DonorIdentity"));
        db.Database.GetPendingMigrations().Should().BeEmpty();
        (await TableExists(connectionString, "auth", "users")).Should().BeTrue();
        (await TableExists(connectionString, "auth", "member_profiles")).Should().BeTrue();
        (await TableExists(connectionString, "auth", "roles")).Should().BeTrue();
        (await TableExists(connectionString, "auth", "refresh_tokens")).Should().BeTrue();
        (await TableExists(connectionString, "auth", "__EFMigrationsHistory")).Should().BeTrue();
        (await TableExists(connectionString, "public", "users")).Should().BeFalse();
    }

    [RequiresPostgresFact]
    public async Task IdentityMigrationDropsPlainTextPasswordsAndKeepsProfilesAndRoles()
    {
        var databaseName = await TestPostgres.CreateUniqueDatabaseAsync("auth_upgrade_test");
        var connectionString = TestPostgres.ConnectionStringFor(databaseName);
        try
        {
            var options = new DbContextOptionsBuilder<AuthDbContext>()
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "auth"))
                .Options;
            await using var db = new AuthDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261012143134_InitialPostgreSql");
            await Execute(connectionString, """
                INSERT INTO auth.users ("Id","Email","Password","Role","Status","CreatedAt","FirstName","VolunteeingExperience","IsMailingAddressSameAsPermanentAddress")
                VALUES ('usr_a','a@example.test','plain-text-secret','admin','active',now(),'বাংলা','5 years',true),
                       ('usr_b','b@example.test','another-secret','editor','active',now(),'Bee',NULL,false);
                """);

            await migrator.MigrateAsync();

            (await Scalar(connectionString, "SELECT count(*) FROM information_schema.columns WHERE table_schema='auth' AND table_name='users' AND column_name IN ('Password','Role','FirstName')")).Should().Be(0);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.users WHERE \"PasswordHash\" IS NOT NULL")).Should().Be(0);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.users WHERE \"PasswordHash\" ILIKE '%secret%' OR \"SecurityStamp\" ILIKE '%secret%' OR \"PhoneNumber\" IS NOT NULL")).Should().Be(0);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.member_profiles WHERE \"UserId\"='usr_a' AND \"FirstName\"='বাংলা' AND \"VolunteeingExperience\"='5 years' AND \"IsMailingAddressSameAsPermanentAddress\"")).Should().Be(1);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.roles")).Should().Be(9);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.role_claims rc JOIN auth.roles r ON r.\"Id\"=rc.\"RoleId\" WHERE r.\"Name\"='SuperAdmin'")).Should().Be(15);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.role_claims rc JOIN auth.roles r ON r.\"Id\"=rc.\"RoleId\" WHERE r.\"Name\"='Admin' AND rc.\"ClaimValue\"='roles.manage'")).Should().Be(0);
            (await Scalar(connectionString, "SELECT count(*) FROM auth.user_roles ur JOIN auth.roles r ON r.\"Id\"=ur.\"RoleId\" WHERE (ur.\"UserId\"='usr_a' AND r.\"Name\"='Admin') OR (ur.\"UserId\"='usr_b' AND r.\"Name\"='Member')")).Should().Be(2);
        }
        finally
        {
            await TestPostgres.DropDatabaseAsync(databaseName);
        }
    }

    [RequiresPostgresFact]
    public async Task DonorIdentityMigrationAddsTheFlagAndGivesAnExistingAdminTheFourSponsorshipKeysOnce()
    {
        var databaseName = await TestPostgres.CreateUniqueDatabaseAsync("auth_donor_identity_test");
        var connectionString = TestPostgres.ConnectionStringFor(databaseName);
        try
        {
            var options = new DbContextOptionsBuilder<AuthDbContext>()
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "auth"))
                .Options;
            await using var db = new AuthDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261030211341_AuditActorRedaction");
            const string adminClaim = "SELECT count(*) FROM auth.role_claims rc JOIN auth.roles r ON r.\"Id\"=rc.\"RoleId\" WHERE r.\"Name\"='Admin' AND rc.\"ClaimType\"='permissions' AND rc.\"ClaimValue\"=";
            (await Scalar(connectionString, adminClaim + "'sponsorship.view'")).Should().Be(0);

            await migrator.MigrateAsync();

            foreach (var key in new[] { "finance.donor.provision", "sponsorship.view", "sponsorship.student.manage", "sponsorship.link.manage" })
            {
                (await Scalar(connectionString, adminClaim + $"'{key}'")).Should().Be(1, key);
            }

            (await Scalar(connectionString, adminClaim + "'sponsorship.link.void'")).Should().Be(0, "only SuperAdmin may void a link");
            (await Scalar(connectionString, "SELECT count(*) FROM information_schema.columns WHERE table_schema='auth' AND table_name='users' AND column_name='MustChangePassword' AND is_nullable='NO'")).Should().Be(1);

            // The migration ran once: a key an administrator removes afterwards is not given back by a later run.
            await Execute(connectionString, "DELETE FROM auth.role_claims WHERE \"ClaimValue\"='sponsorship.view' AND \"RoleId\" IN (SELECT \"Id\" FROM auth.roles WHERE \"Name\"='Admin')");
            await migrator.MigrateAsync();
            (await Scalar(connectionString, adminClaim + "'sponsorship.view'")).Should().Be(0);
        }
        finally
        {
            await TestPostgres.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> Scalar(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [RequiresPostgresFact]
    public async Task ReportingMigrationsApplyToAFreshDatabaseAndAddTheScheduleDeliveryColumnsAndTheCreatorNameWithoutTouchingExistingRows()
    {
        var databaseName = await TestPostgres.CreateUniqueDatabaseAsync("reporting_migration_test");
        var connectionString = TestPostgres.ConnectionStringFor(databaseName);
        try
        {
            var options = new DbContextOptionsBuilder<ReportingDbContext>()
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "reporting"))
                .Options;
            await using var db = new ReportingDbContext(options);
            var migrator = db.GetService<IMigrator>();

            await migrator.MigrateAsync("20261127092739_AnalyticsEvents");
            await Execute(connectionString, """
                INSERT INTO reporting.report_schedules ("Id","ReportId","DayOfMonth","HourUtc","Formats","ParametersJson","Active","NextRunAt","FailureCount","CreatedAt")
                VALUES ('sch_old','rpt_old',5,4,'xlsx','{}',true,now(),2,now());
                """);
            await Execute(connectionString, """
                INSERT INTO reporting.report_definitions ("Id","Name","Template","ParametersJson","Sensitive","CreatedBy","CreatedAt")
                VALUES ('rpt_old','Old report','impact-summary','{}',false,'usr_old',now());
                """);
            (await Scalar(connectionString, "SELECT count(*) FROM information_schema.columns WHERE table_schema='reporting' AND table_name='report_definitions' AND column_name='CreatedByName'")).Should().Be(0);
            (await Scalar(connectionString, "SELECT count(*) FROM information_schema.columns WHERE table_schema='reporting' AND table_name='report_schedules' AND column_name IN ('LastAttemptAt','LastFailureCode','LastFailureReason','LastDeliveredPeriod')")).Should().Be(0);

            await migrator.MigrateAsync();

            db.Database.GetAppliedMigrations().Should().HaveCount(6).And.Contain(m => m.EndsWith("AddScheduleDeliveryFields", StringComparison.Ordinal)).And.Contain(m => m.EndsWith("AddReportCreatedByName", StringComparison.Ordinal));
            db.Database.GetPendingMigrations().Should().BeEmpty();
            db.Database.HasPendingModelChanges().Should().BeFalse("the snapshot must match the model");
            (await TableExists(connectionString, "reporting", "report_schedules")).Should().BeTrue();
            (await TableExists(connectionString, "public", "report_schedules")).Should().BeFalse();
            (await Scalar(connectionString, """
                SELECT count(*) FROM information_schema.columns WHERE table_schema='reporting' AND table_name='report_schedules' AND is_nullable='YES' AND (
                    (column_name='LastAttemptAt' AND data_type='timestamp with time zone') OR
                    (column_name='LastFailureCode' AND data_type='character varying' AND character_maximum_length=40) OR
                    (column_name='LastFailureReason' AND data_type='character varying' AND character_maximum_length=200) OR
                    (column_name='LastDeliveredPeriod' AND data_type='character varying' AND character_maximum_length=16))
                """)).Should().Be(4);
            (await Scalar(connectionString, """SELECT count(*) FROM reporting.report_schedules WHERE "Id"='sch_old' AND "FailureCount"=2 AND "LastAttemptAt" IS NULL AND "LastFailureCode" IS NULL AND "LastFailureReason" IS NULL AND "LastDeliveredPeriod" IS NULL""")).Should().Be(1);
            (await Scalar(connectionString, """
                SELECT count(*) FROM information_schema.columns WHERE table_schema='reporting' AND table_name='report_definitions' AND column_name='CreatedByName'
                AND is_nullable='YES' AND data_type='character varying' AND character_maximum_length=254
                """)).Should().Be(1);
            (await Scalar(connectionString, """SELECT count(*) FROM reporting.report_definitions WHERE "Id"='rpt_old' AND "CreatedBy"='usr_old' AND "Name"='Old report' AND "CreatedByName" IS NULL""")).Should().Be(1);
        }
        finally
        {
            await TestPostgres.DropDatabaseAsync(databaseName);
        }
    }

    [RequiresPostgresFact]
    public async Task CtaMigrationSeedsBengaliTextAndUsesBengaliCollation()
    {
        TestPostgres.EnsureDatabaseExists("cta_test");
        var connectionString = TestPostgres.ConnectionStringFor("cta_test");
        using var factory = new PostgresCtaApiFactory(connectionString);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CtaDbContext>();

        db.Database.GetAppliedMigrations().Should().ContainSingle().Which.Should().Contain("InitialPostgreSql");
        (await TableExists(connectionString, "cta", "cta_submissions")).Should().BeTrue();
        (await TableExists(connectionString, "cta", "__EFMigrationsHistory")).Should().BeTrue();
        var seed = await db.Submissions.SingleAsync(s => s.Id == "subm_dev_bengali");
        seed.ValuesJson.Should().Contain("বাংলা");

        var prefix = $"collation_{Guid.NewGuid():N}_";
        var names = new[] { "ই", "আ", "অ" };
        db.Submissions.AddRange(names.Select((name, index) => new CtaSubmissionEntity
        {
            Id = prefix + index,
            FormName = "contact",
            CtaType = "contact",
            Language = "bn",
            SourcePath = "/contact",
            ValuesJson = "{}",
            FirstName = name,
            SubmittedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        }));
        await db.SaveChangesAsync();

        var ordered = await db.Submissions.Where(s => s.Id.StartsWith(prefix))
            .OrderBy(s => s.FirstName).Select(s => s.FirstName).ToListAsync();
        ordered.Should().Equal("অ", "আ", "ই");
    }

    private static async Task<bool> TableExists(string connectionString, string schema, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = @schema AND table_name = @table)", connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }
}
