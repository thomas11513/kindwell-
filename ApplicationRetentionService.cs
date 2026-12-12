using Microsoft.Data.Sqlite;

public sealed class ApplicationRetentionService : BackgroundService
{
    private readonly ILogger<ApplicationRetentionService> _logger;
    private readonly HttpClient _persona = new() { BaseAddress = new Uri("https://api.withpersona.com/"), Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _connectionString;
    private readonly string _privateFilesPath;

    public ApplicationRetentionService(IWebHostEnvironment environment, ILogger<ApplicationRetentionService> logger)
    {
        _logger = logger;
        var dataDirectory = Environment.GetEnvironmentVariable("DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDirectory)) dataDirectory = Path.Combine(environment.ContentRootPath, "App_Data");
        Directory.CreateDirectory(dataDirectory);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDirectory, "kindwell.db"), ForeignKeys = true }.ToString();
        _privateFilesPath = Path.Combine(dataDirectory, "private-application-files");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try { await RedactExpiredApplications(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { _logger.LogError(exception, "Application identity-data retention check failed."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RedactExpiredApplications(CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable("PERSONA_API_KEY");
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(cancellationToken);
        await using var due = db.CreateCommand();
        due.CommandText = "SELECT id,persona_inquiry_id FROM fundraiser_applications WHERE status IN ('published','rejected') AND identity_redact_at <= $now AND identity_redacted_at IS NULL";
        due.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        var applications = new List<(long id, string? inquiryId)>();
        await using (var reader = await due.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                applications.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));

        foreach (var application in applications)
        {
            var storedFiles = new List<string>();
            await using (var files = db.CreateCommand())
            {
                files.CommandText = "SELECT stored_name FROM fundraiser_application_files WHERE application_id=$id";
                files.Parameters.AddWithValue("$id", application.id);
                await using var reader = await files.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) storedFiles.Add(reader.GetString(0));
            }
            foreach (var storedFile in storedFiles)
            {
                var path = Path.Combine(_privateFilesPath, Path.GetFileName(storedFile));
                if (File.Exists(path)) File.Delete(path);
            }

            await using (var cleanup = db.CreateCommand())
            {
                cleanup.CommandText = "UPDATE fundraiser_applications SET persona_hosted_url=NULL,identity_status='redaction_pending',phone=CASE WHEN status='rejected' THEN NULL ELSE phone END,email=CASE WHEN status='rejected' THEN NULL ELSE email END WHERE id=$id; DELETE FROM fundraiser_application_files WHERE application_id=$id";
                cleanup.Parameters.AddWithValue("$id", application.id);
                await cleanup.ExecuteNonQueryAsync(cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _logger.LogError("Local identity files were removed, but Persona data for application {ApplicationId} could not be redacted because PERSONA_API_KEY is not configured.", application.id);
                continue;
            }
            if (string.IsNullOrWhiteSpace(application.inquiryId))
            {
                _logger.LogError("Local identity files were removed, but Persona data for application {ApplicationId} could not be redacted because no inquiry ID is recorded.", application.id);
                continue;
            }

            using var request = new HttpRequestMessage(HttpMethod.Delete, $"api/v1/inquiries/{Uri.EscapeDataString(application.inquiryId)}");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Add("Persona-Version", "2023-01-05");
            using var response = await _persona.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogError("Persona refused identity-data redaction for application {ApplicationId} (HTTP {Status}).", application.id, (int)response.StatusCode);
                continue;
            }

            await using var complete = db.CreateCommand();
            complete.CommandText = "UPDATE fundraiser_applications SET identity_redacted_at=$date,persona_inquiry_id=NULL,persona_hosted_url=NULL,identity_status='redacted',phone=CASE WHEN status='rejected' THEN NULL ELSE phone END,email=CASE WHEN status='rejected' THEN NULL ELSE email END WHERE id=$id AND identity_redacted_at IS NULL; DELETE FROM fundraiser_application_files WHERE application_id=$id";
            complete.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
            complete.Parameters.AddWithValue("$id", application.id);
            await complete.ExecuteNonQueryAsync(cancellationToken);
            _logger.LogInformation("Redacted identity data and private application files for application {ApplicationId}.", application.id);
        }
    }
}
