namespace Communication.Data;

/// <summary>
/// Seeds dummy inmates + authorized people once at startup (idempotent — keyed
/// on registry number, so re-runs do nothing). Runs after the DB-readiness check.
/// For demo/dev convenience; remove or gate behind an env flag for production.
/// </summary>
public sealed class DataSeeder(IPeopleRepository people, ILogger<DataSeeder> logger) : IHostedService
{
    private static readonly (string Registry, string Name, string Facility, (string Name, string? Email, string? Phone)[] Visitors)[] Seed =
    [
        ("REG-1001", "John Doe", "North Facility",
        [
            ("Mary Doe", "mary.doe@example.com", "+355690000001"),
            ("Peter Doe", "peter.doe@example.com", "+355690000002"),
        ]),
        ("REG-1002", "Jane Smith", "South Facility",
        [
            ("Robert Smith", "robert.smith@example.com", "+355690000003"),
        ]),
        ("REG-1003", "Carlos Ruiz", "East Facility",
        [
            ("Lucia Ruiz", "lucia.ruiz@example.com", "+355690000004"),
            ("Ana Ruiz", null, "+355690000005"),
        ]),
    ];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var inserted = 0;
            foreach (var inmate in Seed)
            {
                if (await people.InmateExistsByRegistryAsync(inmate.Registry, cancellationToken))
                    continue;

                var inmateId = await people.InsertInmateAsync(
                    inmate.Registry, inmate.Name, inmate.Facility, cancellationToken);

                foreach (var v in inmate.Visitors)
                    await people.InsertAuthorizedPersonAsync(inmateId, v.Name, v.Email, v.Phone, cancellationToken);

                inserted++;
            }

            logger.LogInformation("data seeder: {Count} dummy inmate(s) inserted (existing left untouched)", inserted);
        }
        catch (Exception ex)
        {
            // Don't crash the app if the schema isn't applied yet — just warn.
            logger.LogWarning(ex,
                "data seeder skipped: {Message}. Did you run the schema (db-init / schema.sqlserver.sql)?",
                ex.Message);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
