using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
var fundraiserCategories = new[] { "War", "Africa Kids", "Kindwell Community Groups", "Animals", "Animals and Pets", "Business", "Cancer Treatment", "Children and Families", "Community", "Community Projects", "Competitions", "Creative", "Education", "Emergencies", "Emergency and Crisis", "Environment", "Events", "Faith", "Family", "Family Support", "Funerals & Memorials", "Medical", "Medical and Healthcare", "Memorial and Funeral", "Monthly Bills", "Newlyweds", "Other", "Sports", "Travel", "Ukraine Relief", "Volunteer", "Wishes", "Emergency", "Memorial" };
var applicationCategories = fundraiserCategories;
var databasePath = Path.Combine(Environment.GetEnvironmentVariable("DATA_DIR") is { Length: > 0 } dataDir ? dataDir : Path.Combine(builder.Environment.ContentRootPath, "App_Data"), "kindwell.db");
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();
var privateApplicationFilesPath = Path.Combine(Path.GetDirectoryName(databasePath)!, "private-application-files");
Directory.CreateDirectory(privateApplicationFilesPath);

builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddHostedService<ApplicationRetentionService>();
builder.Services.AddRateLimiter(options => options.AddPolicy("admin-login", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
{
    PermitLimit = 5,
    Window = TimeSpan.FromMinutes(1),
    QueueLimit = 0,
    AutoReplenishment = true
})));
builder.Services.AddRateLimiter(options => options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
{
    PermitLimit = 10,
    Window = TimeSpan.FromMinutes(1),
    QueueLimit = 0,
    AutoReplenishment = true
})));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("comments", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = 5,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    }));
});
builder.Services.AddRateLimiter(options => options.AddPolicy("contact", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
{
    PermitLimit = 3,
    Window = TimeSpan.FromMinutes(10),
    QueueLimit = 0,
    AutoReplenishment = true
})));
builder.Services.AddRateLimiter(options => options.AddPolicy("social-video", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
{
    PermitLimit = 5,
    Window = TimeSpan.FromMinutes(1),
    QueueLimit = 0,
    AutoReplenishment = true
})));
builder.Services.AddRateLimiter(options => options.AddPolicy("applications", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
{
    PermitLimit = 30,
    Window = TimeSpan.FromMinutes(10),
    QueueLimit = 0,
    AutoReplenishment = true
})));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "kindwell.admin";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
}).AddCookie("UserCookie", options =>
{
    options.Cookie.Name = "kindwell.user";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
    options.SlidingExpiration = true;
});
builder.Services.AddAuthorization(options => options.AddPolicy("Administrator", policy => policy.RequireRole("Administrator")));

var paymentwingsHttp = new HttpClient { BaseAddress = new Uri("https://api.paymentwings.com"), Timeout = TimeSpan.FromSeconds(20) };
var paylioHttp = new HttpClient { BaseAddress = new Uri("https://paylio.org/api/v1/"), Timeout = TimeSpan.FromSeconds(20) };
var onePayHttp = new HttpClient { BaseAddress = new Uri("https://api.1pay.cx/"), Timeout = TimeSpan.FromSeconds(20) };
var personaHttp = new HttpClient { BaseAddress = new Uri("https://api.withpersona.com/"), Timeout = TimeSpan.FromSeconds(20) };
var app = builder.Build();
using var socialImages = new SocialImages(app.Environment);
using var socialVideos = new SocialVideos(socialImages);
await InitializeDatabase();
await EnsureCommunityFundraiser();
IReadOnlyList<string> donationCurrencies = CurrencyRules.ParseAllowed(Environment.GetEnvironmentVariable("DONATION_CURRENCIES"));
if (donationCurrencies.Count == 0) donationCurrencies = ["USD"];
var rateCacheMinutes = int.TryParse(Environment.GetEnvironmentVariable("RATE_CACHE_MINUTES"), out var configuredCache) ? Math.Clamp(configuredCache, 1, 1440) : 60;
var rateMaxStaleHours = int.TryParse(Environment.GetEnvironmentVariable("RATE_MAX_STALE_HOURS"), out var configuredStale) ? Math.Clamp(configuredStale, 1, 168) : 24;
var rateService = new ExchangeRateService(
    OpenDatabase,
    new HttpClient { Timeout = TimeSpan.FromSeconds(10) },
    app.Logger,
    Environment.GetEnvironmentVariable("EXCHANGE_RATE_API_URL") ?? "https://open.er-api.com/v6/latest/USD",
    TimeSpan.FromMinutes(rateCacheMinutes),
    TimeSpan.FromHours(rateMaxStaleHours),
    donationCurrencies);
var geoIp = new GeoIpService(
    new HttpClient { Timeout = TimeSpan.FromSeconds(5) },
    app.Logger,
    Environment.GetEnvironmentVariable("GEOIP_API_URL") ?? "https://ipwho.is/{ip}");
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
    KnownNetworks = { },
    KnownProxies = { }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/api/csrf", (HttpContext context, IAntiforgery antiforgery) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    return Results.Ok(new { token = tokens.RequestToken });
});

app.MapGet("/api/fundraisers", async () =>
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT slug,title,summary,story,image_url,goal,raised+reported_raised,donation_count,reported_raised,reported_donation_count,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio FROM fundraisers WHERE published=1 ORDER BY featured DESC, created_at DESC";
    await using var reader = await command.ExecuteReaderAsync();
    var campaigns = new List<object>();
    while (await reader.ReadAsync()) campaigns.Add(ReadFundraiser(reader));
    return Results.Ok(campaigns);
});

app.MapGet("/fundraisers/{slug}", async (string slug, CancellationToken cancellationToken) =>
{
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT slug,title,summary,story,image_url,organizer_name,goal,raised+reported_raised,category FROM fundraisers WHERE slug=$slug AND published=1";
    command.Parameters.AddWithValue("$slug", slug);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var template = await System.IO.File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "index.html"), cancellationToken);
    if (!await reader.ReadAsync(cancellationToken))
        return Results.Content(template, "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);

    var configuredBase = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
    var baseUrl = string.IsNullOrWhiteSpace(configuredBase) ? "https://kindwell.care" : configuredBase.Trim().TrimEnd('/');
    if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var publicOrigin) || publicOrigin.Scheme != Uri.UriSchemeHttps
        || !string.IsNullOrEmpty(publicOrigin.UserInfo) || publicOrigin.AbsolutePath != "/" || !string.IsNullOrEmpty(publicOrigin.Query) || !string.IsNullOrEmpty(publicOrigin.Fragment))
    {
        app.Logger.LogError("PUBLIC_BASE_URL must be an HTTPS origin to generate fundraiser social previews.");
        return Results.Problem("Fundraiser previews are temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var configuredShareBase = Environment.GetEnvironmentVariable("SHARE_BASE_URL");
    var shareBase = string.IsNullOrWhiteSpace(configuredShareBase) ? "https://kindwell.care" : configuredShareBase.Trim().TrimEnd('/');
    if (!Uri.TryCreate(shareBase, UriKind.Absolute, out var shareOrigin) || shareOrigin.Scheme != Uri.UriSchemeHttps
        || !string.IsNullOrEmpty(shareOrigin.UserInfo) || shareOrigin.AbsolutePath != "/" || !string.IsNullOrEmpty(shareOrigin.Query) || !string.IsNullOrEmpty(shareOrigin.Fragment))
    {
        app.Logger.LogError("SHARE_BASE_URL must be an HTTPS origin to generate fundraiser social previews.");
        return Results.Problem("Fundraiser previews are temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var title = reader.GetString(1).Trim();
    var description = reader.GetString(2).Trim();
    if (description.Length == 0) description = reader.GetString(3).Trim();
    var canonical = new Uri(shareOrigin, "/fundraisers/" + Uri.EscapeDataString(reader.GetString(0))).AbsoluteUri;
    var imageValue = reader.GetString(4).Trim();
    Uri? imageUri = null;
    if (imageValue.StartsWith('/') && !imageValue.StartsWith("//", StringComparison.Ordinal) && !imageValue.Contains('\\'))
        Uri.TryCreate(publicOrigin, imageValue, out imageUri);
    else if (Uri.TryCreate(imageValue, UriKind.Absolute, out var externalImage) && externalImage.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(externalImage.UserInfo))
        imageUri = externalImage;
    if (imageUri is null)
        app.Logger.LogWarning("Fundraiser {Slug} has no valid HTTPS cover image for social previews.", slug);

    Func<string, string> encode = HtmlEncoder.Default.Encode;
    var metadata = new StringBuilder()
        .Append("<meta name=\"description\" content=\"").Append(encode(description)).Append("\">\n")
        .Append("<link rel=\"canonical\" href=\"").Append(encode(canonical)).Append("\">\n")
        .Append("<meta property=\"og:title\" content=\"").Append(encode(title)).Append("\">\n")
        .Append("<meta property=\"og:description\" content=\"").Append(encode(description)).Append("\">\n")
        .Append("<meta property=\"og:url\" content=\"").Append(encode(canonical)).Append("\">\n")
        .Append("<meta property=\"og:type\" content=\"website\">\n")
        .Append("<meta property=\"og:site_name\" content=\"Kindwell\">\n")
        .Append("<meta name=\"twitter:card\" content=\"summary_large_image\">\n")
        .Append("<meta name=\"twitter:title\" content=\"").Append(encode(title)).Append("\">\n")
        .Append("<meta name=\"twitter:description\" content=\"").Append(encode(description)).Append("\">\n");
    if (imageUri is not null)
    {
        try
        {
            var details = new SocialImageData(imageValue, title, reader.GetString(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetString(8));
            var version = socialImages.Version(details, publicOrigin);
            var socialImage = new Uri(shareOrigin, "/social-images/" + Uri.EscapeDataString(reader.GetString(0)) + ".jpg?v=" + version).AbsoluteUri;
            metadata.Append("<meta property=\"og:image\" content=\"").Append(encode(socialImage)).Append("\">\n")
                .Append("<meta name=\"twitter:image\" content=\"").Append(encode(socialImage)).Append("\">\n")
                .Append("<meta property=\"og:image:width\" content=\"1200\">\n")
                .Append("<meta property=\"og:image:height\" content=\"630\">\n")
                .Append("<meta property=\"og:image:type\" content=\"image/jpeg\">\n");
        }
        catch (InvalidDataException issue)
        {
            app.Logger.LogWarning(issue, "Fundraiser {Slug} has an invalid cover image path for social previews.", slug);
        }
    }
    const string defaultDescription = "<meta name=\"description\" content=\"Find a cause close to your heart. Give with care, and help your community move forward with Kindwell.\">";
    const string defaultTitle = "<title>Kindwell — Good things grow together</title>";
    if (!template.Contains(defaultDescription, StringComparison.Ordinal) || !template.Contains(defaultTitle, StringComparison.Ordinal))
        throw new InvalidOperationException("The fundraiser HTML template is missing its metadata placeholders.");
    template = template.Replace(defaultDescription, metadata.ToString(), StringComparison.Ordinal)
        .Replace(defaultTitle, $"<title>{encode(title)} | Kindwell</title>", StringComparison.Ordinal);
    return Results.Content(template, "text/html; charset=utf-8");
});

app.MapGet("/social-images/{slug}.jpg", async (string slug, HttpContext context, CancellationToken cancellationToken) =>
{
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT image_url,title,organizer_name,goal,raised+reported_raised,category FROM fundraisers WHERE slug=$slug AND published=1";
    command.Parameters.AddWithValue("$slug", slug);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    var details = new SocialImageData(reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5));
    await reader.CloseAsync();
    var configuredBase = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
    var baseUrl = string.IsNullOrWhiteSpace(configuredBase) ? "https://kindwell.care" : configuredBase.Trim().TrimEnd('/');
    if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var publicOrigin) || publicOrigin.Scheme != Uri.UriSchemeHttps
        || !string.IsNullOrEmpty(publicOrigin.UserInfo) || publicOrigin.AbsolutePath != "/" || !string.IsNullOrEmpty(publicOrigin.Query) || !string.IsNullOrEmpty(publicOrigin.Fragment))
    {
        app.Logger.LogError("PUBLIC_BASE_URL must be an HTTPS origin to generate fundraiser social images.");
        return Results.Problem("Fundraiser social images are temporarily unavailable.", statusCode: 503);
    }
    try
    {
        var version = socialImages.Version(details, publicOrigin);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var bytes = await socialImages.GenerateAsync(details, publicOrigin, slug + ":" + version, timeout.Token);
        context.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.File(bytes, "image/jpeg");
    }
    catch (Exception issue) when (issue is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
    {
        if (cancellationToken.IsCancellationRequested) throw;
        app.Logger.LogWarning(issue, "Could not generate the social image for fundraiser {Slug}.", slug);
        return Results.Problem("The fundraiser social image is temporarily unavailable.", statusCode: 502);
    }
}).WithName("FundraiserSocialImage").WithSummary("Get a fundraiser's generated social-sharing image")
  .Produces(StatusCodes.Status200OK, contentType: "image/jpeg").Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status502BadGateway);

app.MapGet("/social-videos/{slug}.mp4", async (string slug, HttpContext context, CancellationToken cancellationToken) =>
{
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT image_url,title,organizer_name,goal,raised+reported_raised,story,summary,category FROM fundraisers WHERE slug=$slug AND published=1";
    command.Parameters.AddWithValue("$slug", slug);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    var details = new SocialImageData(reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetString(7));
    var story = reader.GetString(5).Trim();
    if (story.Length == 0) story = reader.GetString(6).Trim();
    await reader.CloseAsync();
    var configuredBase = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
    var baseUrl = string.IsNullOrWhiteSpace(configuredBase) ? "https://kindwell.care" : configuredBase.Trim().TrimEnd('/');
    if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var publicOrigin) || publicOrigin.Scheme != Uri.UriSchemeHttps
        || !string.IsNullOrEmpty(publicOrigin.UserInfo) || publicOrigin.AbsolutePath != "/" || !string.IsNullOrEmpty(publicOrigin.Query) || !string.IsNullOrEmpty(publicOrigin.Fragment))
    {
        app.Logger.LogError("PUBLIC_BASE_URL must be an HTTPS origin to generate fundraiser videos.");
        return Results.Problem("Fundraiser videos are temporarily unavailable.", statusCode: 503);
    }
    try
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var video = await socialVideos.GenerateAsync(details, story, publicOrigin, timeout.Token);
        if (video is null)
        {
            context.Response.Headers.RetryAfter = "30";
            return Results.Problem("Video generation is busy. Please try again shortly.", statusCode: 503);
        }
        context.Response.Headers.CacheControl = "no-store";
        return Results.File(video, "video/mp4", "kindwell-fundraiser.mp4");
    }
    catch (Exception issue) when (issue is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
    {
        if (cancellationToken.IsCancellationRequested) throw;
        app.Logger.LogWarning(issue, "Could not generate the social video for fundraiser {Slug}.", slug);
        return Results.Problem("The fundraiser video could not be generated. Please try again later.", statusCode: 502);
    }
}).RequireRateLimiting("social-video").WithName("FundraiserSocialVideo")
  .WithSummary("Download a current fundraiser sharing video")
  .Produces(StatusCodes.Status200OK, contentType: "video/mp4").Produces(StatusCodes.Status404NotFound)
  .Produces(StatusCodes.Status429TooManyRequests).Produces(StatusCodes.Status502BadGateway).Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/api/payment-demo", async () =>
{
    await using var db = await OpenDatabase();
    var now = DateTimeOffset.UtcNow;
    await using (var snapshot = db.CreateCommand())
    {
        snapshot.CommandText = """
            INSERT OR IGNORE INTO payment_demo_snapshots(fundraiser_id,starting_amount,goal,started_at)
            SELECT id,raised+reported_raised,goal,$started FROM fundraisers WHERE published=1;
            """;
        snapshot.Parameters.AddWithValue("$started", now.ToString("O"));
        await snapshot.ExecuteNonQueryAsync();
    }
    await using var query = db.CreateCommand();
    query.CommandText = """
        SELECT f.slug,f.title,s.starting_amount,s.goal,s.started_at
        FROM payment_demo_snapshots s JOIN fundraisers f ON f.id=s.fundraiser_id
        WHERE f.published=1 ORDER BY f.featured DESC,f.created_at DESC;
        """;
    await using var reader = await query.ExecuteReaderAsync();
    var items = new List<object>();
    while (await reader.ReadAsync())
        items.Add(new { slug = reader.GetString(0), title = reader.GetString(1), startingAmount = reader.GetInt64(2), goal = reader.GetInt64(3), startedAt = reader.GetString(4) });
    return Results.Ok(new { serverTime = now.ToString("O"), items });
});

app.MapGet("/api/fundraisers/search", async (string? q, string? category, string? sort, int page = 1, int pageSize = 12) =>
{
    var search = q?.Trim() ?? "";
    if (search.Length > 120) return Results.BadRequest(new { error = "Search text must be 120 characters or fewer." });
    if (!string.IsNullOrWhiteSpace(category) && !fundraiserCategories.Contains(category, StringComparer.Ordinal))
        return Results.BadRequest(new { error = "Choose a valid fundraiser category." });

    page = Math.Max(page, 1);
    pageSize = Math.Clamp(pageSize, 1, 24);
    var orderBy = sort switch
    {
        "most-donated" => "(donation_count + reported_donation_count) DESC, created_at DESC",
        "closest-to-goal" => "CASE WHEN goal > 0 THEN CAST(raised + reported_raised AS REAL) / goal ELSE 0 END DESC, created_at DESC",
        "highest-raised" => "(raised + reported_raised) DESC, created_at DESC",
        "recent" => "created_at DESC",
        "needs-momentum" => "CASE WHEN goal > 0 THEN CAST(raised + reported_raised AS REAL) / goal ELSE 0 END ASC, created_at DESC",
        _ => "featured DESC, created_at DESC"
    };
    var escapedSearch = search.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
    var searchPattern = $"%{escapedSearch}%";

    await using var db = await OpenDatabase();
    await using var countCommand = db.CreateCommand();
    countCommand.CommandText = """
        SELECT COUNT(*) FROM fundraisers
        WHERE published=1
          AND ($category IS NULL OR category=$category)
          AND ($search='' OR title LIKE $pattern ESCAPE '\' OR summary LIKE $pattern ESCAPE '\' OR story LIKE $pattern ESCAPE '\' OR category LIKE $pattern ESCAPE '\' OR organizer_name LIKE $pattern ESCAPE '\' OR organizer_location LIKE $pattern ESCAPE '\')
        """;
    countCommand.Parameters.AddWithValue("$category", string.IsNullOrWhiteSpace(category) ? DBNull.Value : category);
    countCommand.Parameters.AddWithValue("$search", search);
    countCommand.Parameters.AddWithValue("$pattern", searchPattern);
    var total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    var pages = (int)Math.Ceiling(total / (double)pageSize);
    page = Math.Min(page, Math.Max(1, pages));

    await using var command = db.CreateCommand();
    command.CommandText = $"""
        SELECT slug,title,summary,story,image_url,goal,raised+reported_raised,donation_count+reported_donation_count,reported_raised,reported_donation_count,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio
        FROM fundraisers
        WHERE published=1
          AND ($category IS NULL OR category=$category)
          AND ($search='' OR title LIKE $pattern ESCAPE '\' OR summary LIKE $pattern ESCAPE '\' OR story LIKE $pattern ESCAPE '\' OR category LIKE $pattern ESCAPE '\' OR organizer_name LIKE $pattern ESCAPE '\' OR organizer_location LIKE $pattern ESCAPE '\')
        ORDER BY {orderBy}
        LIMIT $limit OFFSET $offset
        """;
    command.Parameters.AddWithValue("$category", string.IsNullOrWhiteSpace(category) ? DBNull.Value : category);
    command.Parameters.AddWithValue("$search", search);
    command.Parameters.AddWithValue("$pattern", searchPattern);
    command.Parameters.AddWithValue("$limit", pageSize);
    command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
    await using var reader = await command.ExecuteReaderAsync();
    var items = new List<object>();
    while (await reader.ReadAsync()) items.Add(ReadFundraiser(reader));
    return Results.Ok(new { items, page, pageSize, total, pages });
});

app.MapGet("/api/fundraisers/{slug}", async (string slug) =>
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id,slug,title,summary,story,image_url,goal,raised+reported_raised,donation_count,raised,reported_raised,reported_donation_count,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio FROM fundraisers WHERE slug=$slug AND published=1";
    command.Parameters.AddWithValue("$slug", slug);
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound(new { error = "This fundraiser could not be found." });
    var campaign = new { id = reader.GetInt64(0), slug = reader.GetString(1), title = reader.GetString(2), summary = reader.GetString(3), story = reader.GetString(4), image = reader.GetString(5), goal = reader.GetInt64(6), raised = reader.GetInt64(7), donations = reader.GetInt64(8), verifiedRaised = reader.GetInt64(9), reportedRaised = reader.GetInt64(10), reportedDonations = reader.GetInt64(11), category = reader.GetString(12), organizerName = reader.GetString(13), organizerLocation = reader.GetString(14), organizerProfileImage = reader.GetString(15), organizerBio = reader.GetString(16) };
    await reader.CloseAsync();
    command.CommandText = "SELECT donor_name,is_anonymous,amount,created_at FROM donations WHERE fundraiser_id=$id AND status='succeeded' ORDER BY created_at DESC LIMIT 8";
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$id", campaign.id);
    await using var donationsReader = await command.ExecuteReaderAsync();
    var donations = new List<object>();
    while (await donationsReader.ReadAsync()) donations.Add(new { name = donationsReader.GetInt64(1) == 1 ? "A kind donor" : donationsReader.GetString(0), amount = donationsReader.GetInt64(2), date = donationsReader.GetString(3) });
    await donationsReader.CloseAsync();
    command.CommandText = "SELECT title,body,created_at FROM campaign_updates WHERE fundraiser_id=$id ORDER BY created_at DESC LIMIT 20";
    await using var updatesReader = await command.ExecuteReaderAsync();
    var updates = new List<object>();
    while (await updatesReader.ReadAsync()) updates.Add(new { title = updatesReader.GetString(0), body = updatesReader.GetString(1), date = updatesReader.GetString(2) });
    await updatesReader.CloseAsync();
    command.CommandText = "SELECT image_url,alt_text FROM fundraiser_photos WHERE fundraiser_id=$id AND sort_order>0 ORDER BY sort_order,id";
    await using var photosReader = await command.ExecuteReaderAsync();
    var photos = new List<object>();
    while (await photosReader.ReadAsync()) photos.Add(new { image = photosReader.GetString(0), alt = photosReader.GetString(1) });
    return Results.Ok(new { campaign, recentDonations = donations, updates, photos });
});

app.MapGet("/api/fundraisers/{slug}/comments", async (string slug, int? page, CancellationToken cancellationToken) =>
{
    var currentPage = Math.Max(page ?? 1, 1);
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT 1 FROM fundraisers WHERE slug=$slug AND published=1";
    command.Parameters.AddWithValue("$slug", slug);
    if (await command.ExecuteScalarAsync(cancellationToken) is null) return Results.NotFound(new { error = "This fundraiser could not be found." });
    command.CommandText = """
        SELECT c.id,c.name,c.body,c.created_at FROM fundraiser_comments c
        JOIN fundraisers f ON f.id=c.fundraiser_id
        WHERE f.slug=$slug AND f.published=1 AND c.hidden=0 ORDER BY c.id DESC LIMIT 21 OFFSET $offset
        """;
    command.Parameters.AddWithValue("$offset", ((long)currentPage - 1) * 20);
    var comments = new List<CommentResponse>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
        comments.Add(new CommentResponse(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture)));
    var hasMore = comments.Count > 20;
    if (hasMore) comments.RemoveAt(20);
    return Results.Ok(new { items = comments, page = currentPage, hasMore });
}).WithSummary("List public fundraiser comments");

app.MapGet("/api/fundraisers/{slug}/comments/{id:long}", async (string slug, long id, CancellationToken cancellationToken) =>
{
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT c.id,c.name,c.body,c.created_at FROM fundraiser_comments c JOIN fundraisers f ON f.id=c.fundraiser_id
        WHERE f.slug=$slug AND f.published=1 AND c.id=$id AND c.hidden=0
        """;
    command.Parameters.AddWithValue("$slug", slug);
    command.Parameters.AddWithValue("$id", id);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    return Results.Ok(new CommentResponse(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture)));
}).WithSummary("Get a public fundraiser comment");

app.MapPost("/api/fundraisers/{slug}/comments", async (string slug, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    var bodySize = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = 20000;
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    if (context.Request.ContentLength > 20000) return Results.BadRequest(new { error = "Your comment is too long." });
    CreateCommentRequest? input;
    try { input = await context.Request.ReadFromJsonAsync<CreateCommentRequest>(cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Check your comment and try again." }); }
    var name = input?.Name?.Trim() ?? "";
    var email = input?.Email?.Trim() ?? "";
    var body = input?.Body?.Trim() ?? "";
    if (name.Length is < 1 or > 100) return Results.BadRequest(new { error = "Enter a name of up to 100 characters." });
    if (email.Length > 0 && (email.Length > 254 || !IsValidEmail(email))) return Results.BadRequest(new { error = "Enter a valid email address or leave it blank." });
    if (body.Length is < 1 or > 2000) return Results.BadRequest(new { error = "Enter a comment of up to 2,000 characters." });
    var createdAt = DateTimeOffset.UtcNow;
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        INSERT INTO fundraiser_comments(fundraiser_id,email,name,body,created_at)
        SELECT id,$email,$name,$body,$created FROM fundraisers WHERE slug=$slug AND published=1;
        """;
    command.Parameters.AddWithValue("$slug", slug);
    command.Parameters.AddWithValue("$email", email);
    command.Parameters.AddWithValue("$name", name);
    command.Parameters.AddWithValue("$body", body);
    command.Parameters.AddWithValue("$created", createdAt.ToString("O"));
    if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) return Results.NotFound(new { error = "This fundraiser could not be found." });
    command.CommandText = "SELECT last_insert_rowid()";
    var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    return Results.Created($"/api/fundraisers/{Uri.EscapeDataString(slug)}/comments/{id}", new CommentResponse(id, name, body, createdAt));
}).RequireRateLimiting("comments").WithSummary("Post a fundraiser comment");

app.MapPost("/api/contact", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    var bodySize = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = 20000;
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    CreateContactRequest? input;
    try { input = await context.Request.ReadFromJsonAsync<CreateContactRequest>(cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Check your message and try again." }); }
    var name = input?.Name?.Trim() ?? "";
    var email = input?.Email?.Trim() ?? "";
    var subject = input?.Subject?.Trim() ?? "";
    var message = input?.Message?.Trim() ?? "";
    if (name.Length is < 1 or > 100) return Results.BadRequest(new { error = "Enter your name (up to 100 characters)." });
    if (email.Length > 0 && (email.Length > 254 || !IsValidEmail(email))) return Results.BadRequest(new { error = "Enter a valid email address or leave it blank." });
    if (subject.Length > 150) return Results.BadRequest(new { error = "Keep the subject under 150 characters." });
    if (message.Length is < 5 or > 3000) return Results.BadRequest(new { error = "Enter a message of 5 to 3,000 characters." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "INSERT INTO contact_messages(name,email,subject,message,created_at) VALUES($n,$e,$s,$m,$c)";
    command.Parameters.AddWithValue("$n", name); command.Parameters.AddWithValue("$e", email);
    command.Parameters.AddWithValue("$s", subject); command.Parameters.AddWithValue("$m", message);
    command.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.ToString("O"));
    await command.ExecuteNonQueryAsync(cancellationToken);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("contact").WithSummary("Send a contact or complaint message");

app.MapPost("/api/withdrawals", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    WithdrawalRequestInput? input;
    try { input = await context.Request.ReadFromJsonAsync<WithdrawalRequestInput>(cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Check your withdrawal request and try again." }); }
    var link = input?.FundraiserLink?.Trim() ?? "";
    var phone = input?.Phone?.Trim() ?? "";
    var platform = input?.SocialPlatform?.Trim() ?? "";
    var handle = input?.SocialHandle?.Trim() ?? "";
    var paymentMethod = input?.PaymentMethod?.Trim() ?? "";
    var paymentDetails = input?.PaymentDetails?.Trim() ?? "";
    if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        return Results.BadRequest(new { error = "Enter the full HTTPS link to your fundraiser." });
    if (!System.Text.RegularExpressions.Regex.IsMatch(phone, @"^\+?[0-9 ()-]{7,30}$"))
        return Results.BadRequest(new { error = "Enter a valid phone number with country code." });
    if (!new[] { "TikTok", "Facebook", "Instagram", "Other" }.Contains(platform, StringComparer.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Choose a social platform." });
    if (handle.Length is < 2 or > 100) return Results.BadRequest(new { error = "Enter your social media handle." });
    if (!new[] { "Crypto", "Bank transfer", "Cash App", "PayPal", "Venmo", "Wire transfer" }.Contains(paymentMethod, StringComparer.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Choose how you want to get paid." });
    if (paymentDetails.Length is < 2 or > 4000) return Results.BadRequest(new { error = "Enter the payment details required for your selected method." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var lookup = db.CreateCommand();
    lookup.CommandText = "SELECT id FROM fundraisers WHERE slug=$slug";
    lookup.Parameters.AddWithValue("$slug", uri.AbsolutePath.Trim('/').Replace("fundraisers/", "", StringComparison.OrdinalIgnoreCase));
    var fundraiserId = await lookup.ExecuteScalarAsync(cancellationToken);
    if (fundraiserId is null or DBNull) return Results.BadRequest(new { error = "We couldn't find that fundraiser link." });
    await using var insert = db.CreateCommand();
    insert.CommandText = "INSERT INTO withdrawal_requests(fundraiser_id,fundraiser_link,phone,social_platform,social_handle,payment_method,payment_details,status,created_at) VALUES($fundraiser,$link,$phone,$platform,$handle,$method,$details,'pending',$date)";
    insert.Parameters.AddWithValue("$fundraiser", Convert.ToInt64(fundraiserId, CultureInfo.InvariantCulture));
    insert.Parameters.AddWithValue("$link", link);
    insert.Parameters.AddWithValue("$phone", phone);
    insert.Parameters.AddWithValue("$platform", platform);
    insert.Parameters.AddWithValue("$handle", handle);
    insert.Parameters.AddWithValue("$method", paymentMethod);
    insert.Parameters.AddWithValue("$details", paymentDetails);
    insert.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
    await insert.ExecuteNonQueryAsync(cancellationToken);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("contact").WithSummary("Submit a fundraiser withdrawal request");

app.MapGet("/api/people/search", async (string? q, int page = 1, int pageSize = 12) =>
{
    var search = q?.Trim() ?? "";
    if (search.Length > 120) return Results.BadRequest(new { error = "Search text must be 120 characters or fewer." });
    page = Math.Max(page, 1);
    pageSize = Math.Clamp(pageSize, 1, 24);
    var escaped = search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    var pattern = $"%{escaped}%";
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT organizer_name,organizer_location,organizer_profile_image,organizer_bio
        FROM fundraisers
        WHERE published=1
          AND organizer_name <> ''
          AND ($search='' OR organizer_name LIKE $pattern ESCAPE '\' OR organizer_location LIKE $pattern ESCAPE '\')
        GROUP BY organizer_name,organizer_location,organizer_profile_image,organizer_bio
        ORDER BY organizer_name COLLATE NOCASE ASC
        LIMIT $limit OFFSET $offset
        """;
    command.Parameters.AddWithValue("$search", search);
    command.Parameters.AddWithValue("$pattern", pattern);
    command.Parameters.AddWithValue("$limit", pageSize);
    command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
    await using var reader = await command.ExecuteReaderAsync();
    var items = new List<object>();
    while (await reader.ReadAsync())
    {
        var name = reader.GetString(0);
        items.Add(new
        {
            name,
            slug = Slugify(name),
            location = reader.GetString(1),
            profileImage = reader.GetString(2),
            bio = reader.GetString(3)
        });
    }
    return Results.Ok(new { items, page, pageSize, total = items.Count, pages = Math.Max(1, (int)Math.Ceiling(items.Count / (double)pageSize)) });
});

app.MapGet("/api/people/{slug}", async (string slug) =>
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT slug,title,summary,story,image_url,goal,raised+reported_raised,donation_count+reported_donation_count,reported_raised,reported_donation_count,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio FROM fundraisers WHERE published=1 ORDER BY created_at DESC";
    await using var reader = await command.ExecuteReaderAsync();
    var matches = new List<object>();
    object? profile = null;
    while (await reader.ReadAsync())
    {
        var name = reader.IsDBNull(11) ? "" : reader.GetString(11);
        if (string.IsNullOrWhiteSpace(name)) continue;
        if (Slugify(name).Equals(slug, StringComparison.OrdinalIgnoreCase))
        {
            if (profile is null)
            {
                profile = new
                {
                    name,
                    slug = Slugify(name),
                    location = reader.GetString(12),
                    profileImage = reader.GetString(13),
                    bio = reader.GetString(14)
                };
            }
            matches.Add(ReadFundraiser(reader));
        }
    }
    if (profile is null) return Results.NotFound(new { error = "This profile could not be found." });
    return Results.Ok(new { profile, fundraisers = matches });
});

var oauthStates = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Provider, DateTimeOffset Expires)>();
var oauthHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

string? OAuthClientId(string provider) => Environment.GetEnvironmentVariable(provider.ToUpperInvariant() + "_CLIENT_ID") is { Length: > 0 } id ? id : null;
bool OAuthConfigured(string provider) => OAuthClientId(provider) is not null && (provider == "apple"
    ? !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPLE_TEAM_ID")) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPLE_KEY_ID")) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPLE_PRIVATE_KEY"))
    : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(provider.ToUpperInvariant() + "_CLIENT_SECRET")));
string OAuthOrigin(HttpContext context)
{
    var configured = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
    return string.IsNullOrWhiteSpace(configured) ? $"{context.Request.Scheme}://{context.Request.Host}" : configured.TrimEnd('/');
}
static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

// Apple's client secret is a short-lived ES256 JWT signed with the developer's private key.
string AppleClientSecret()
{
    var key = Environment.GetEnvironmentVariable("APPLE_PRIVATE_KEY")!.Replace("\\n", "\n");
    var pem = string.Concat(key.Split('\n').Where(line => !line.StartsWith("-----", StringComparison.Ordinal))).Trim();
    using var ecdsa = ECDsa.Create();
    ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(pem), out _);
    var now = DateTimeOffset.UtcNow;
    var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = Environment.GetEnvironmentVariable("APPLE_KEY_ID") }));
    var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = Environment.GetEnvironmentVariable("APPLE_TEAM_ID"), iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(5).ToUnixTimeSeconds(), aud = "https://appleid.apple.com", sub = OAuthClientId("apple") }));
    var signature = ecdsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    return $"{header}.{claims}.{Base64Url(signature)}";
}

app.MapGet("/api/auth/me", async (HttpContext context) =>
{
    var result = await context.AuthenticateAsync("UserCookie");
    var providers = new { google = OAuthConfigured("google"), apple = OAuthConfigured("apple"), facebook = OAuthConfigured("facebook") };
    if (!result.Succeeded) return Results.Ok(new { user = (object?)null, providers });
    return Results.Ok(new { user = new { name = result.Principal!.Identity?.Name ?? "friend", provider = result.Principal.FindFirstValue("provider") }, providers });
});

app.MapPost("/api/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest();
    await context.SignOutAsync("UserCookie");
    return Results.Ok(new { ok = true });
});

app.MapGet("/auth/{provider}", (string provider, HttpContext context) =>
{
    provider = provider.ToLowerInvariant();
    if (provider is not ("google" or "apple" or "facebook") || !OAuthConfigured(provider)) return Results.Redirect("/login?error=not_configured");
    foreach (var stale in oauthStates.Where(pair => pair.Value.Expires < DateTimeOffset.UtcNow).Select(pair => pair.Key).ToList()) oauthStates.TryRemove(stale, out _);
    var state = Base64Url(RandomNumberGenerator.GetBytes(24));
    oauthStates[state] = (provider, DateTimeOffset.UtcNow.AddMinutes(10));
    var redirect = Uri.EscapeDataString($"{OAuthOrigin(context)}/auth/{provider}/callback");
    var clientId = Uri.EscapeDataString(OAuthClientId(provider)!);
    var url = provider switch
    {
        "google" => $"https://accounts.google.com/o/oauth2/v2/auth?client_id={clientId}&redirect_uri={redirect}&response_type=code&scope={Uri.EscapeDataString("openid email profile")}&state={state}&prompt=select_account",
        "facebook" => $"https://www.facebook.com/v19.0/dialog/oauth?client_id={clientId}&redirect_uri={redirect}&response_type=code&scope={Uri.EscapeDataString("public_profile,email")}&state={state}",
        _ => $"https://appleid.apple.com/auth/authorize?client_id={clientId}&redirect_uri={redirect}&response_type=code&response_mode=form_post&scope={Uri.EscapeDataString("name email")}&state={state}"
    };
    return Results.Redirect(url);
});

// Apple returns by POST (form_post); Google and Facebook return by GET.
async Task<IResult> OAuthCallback(string provider, HttpContext context, CancellationToken cancellationToken)
{
    provider = provider.ToLowerInvariant();
    var query = context.Request.HasFormContentType ? context.Request.Form.ToDictionary(pair => pair.Key, pair => pair.Value.ToString()) : context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
    var state = query.GetValueOrDefault("state") ?? "";
    if (!oauthStates.TryRemove(state, out var saved) || saved.Provider != provider || saved.Expires < DateTimeOffset.UtcNow || !OAuthConfigured(provider)) return Results.Redirect("/login?error=failed");
    var code = query.GetValueOrDefault("code");
    if (string.IsNullOrWhiteSpace(code)) return Results.Redirect("/login?error=cancelled");
    try
    {
        var redirectUri = $"{OAuthOrigin(context)}/auth/{provider}/callback";
        var secret = provider == "apple" ? AppleClientSecret() : Environment.GetEnvironmentVariable(provider.ToUpperInvariant() + "_CLIENT_SECRET")!;
        var tokenUrl = provider switch { "google" => "https://oauth2.googleapis.com/token", "facebook" => "https://graph.facebook.com/v19.0/oauth/access_token", _ => "https://appleid.apple.com/auth/token" };
        using var tokenResponse = await oauthHttp.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["client_id"] = OAuthClientId(provider)!, ["client_secret"] = secret
        }), cancellationToken);
        using var tokens = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(cancellationToken));
        if (!tokenResponse.IsSuccessStatusCode) { app.Logger.LogWarning("{Provider} sign-in token exchange was rejected (HTTP {Status}).", provider, (int)tokenResponse.StatusCode); return Results.Redirect("/login?error=failed"); }

        string? subject, name = null, email = null;
        if (provider == "apple")
        {
            // The id_token comes straight from Apple's token endpoint over TLS, so its payload can be read without a separate signature check.
            var parts = tokens.RootElement.GetProperty("id_token").GetString()!.Split('.');
            var padded = parts[1].Replace('-', '+').Replace('_', '/'); padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            using var claims = JsonDocument.Parse(Convert.FromBase64String(padded));
            subject = claims.RootElement.GetProperty("sub").GetString();
            email = claims.RootElement.TryGetProperty("email", out var appleEmail) ? appleEmail.GetString() : null;
            // Apple only sends the name on the very first sign-in.
            if (query.GetValueOrDefault("user") is { Length: > 0 } userJson)
            {
                try
                {
                    using var user = JsonDocument.Parse(userJson);
                    if (user.RootElement.TryGetProperty("name", out var n)) name = $"{(n.TryGetProperty("firstName", out var f) ? f.GetString() : "")} {(n.TryGetProperty("lastName", out var l) ? l.GetString() : "")}".Trim();
                }
                catch (JsonException) { }
            }
        }
        else
        {
            var accessToken = tokens.RootElement.GetProperty("access_token").GetString()!;
            using var profileRequest = new HttpRequestMessage(HttpMethod.Get, provider == "google" ? "https://openidconnect.googleapis.com/v1/userinfo" : "https://graph.facebook.com/me?fields=id,name,email");
            profileRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var profileResponse = await oauthHttp.SendAsync(profileRequest, cancellationToken);
            using var profile = JsonDocument.Parse(await profileResponse.Content.ReadAsStringAsync(cancellationToken));
            if (!profileResponse.IsSuccessStatusCode) return Results.Redirect("/login?error=failed");
            subject = profile.RootElement.TryGetProperty(provider == "google" ? "sub" : "id", out var id) ? id.GetString() : null;
            name = profile.RootElement.TryGetProperty("name", out var nm) ? nm.GetString() : null;
            email = profile.RootElement.TryGetProperty("email", out var em) ? em.GetString() : null;
        }
        if (string.IsNullOrWhiteSpace(subject)) return Results.Redirect("/login?error=failed");
        var display = string.IsNullOrWhiteSpace(name) ? (email?.Split('@')[0] ?? "friend") : name!;
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, $"{provider}:{subject}"), new Claim(ClaimTypes.Name, display),
            new Claim(ClaimTypes.Email, email ?? ""), new Claim("provider", provider)
        }, "UserCookie");
        await context.SignInAsync("UserCookie", new ClaimsPrincipal(identity));
        return Results.Redirect("/login");
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or KeyNotFoundException or FormatException or CryptographicException)
    {
        app.Logger.LogWarning("{Provider} sign-in failed ({Type}).", provider, ex.GetType().Name);
        return Results.Redirect("/login?error=failed");
    }
}
app.MapGet("/auth/{provider}/callback", OAuthCallback);
app.MapPost("/auth/{provider}/callback", OAuthCallback).DisableAntiforgery();

const int PasswordIterations = 210_000;
string HashPassword(string password)
{
    var salt = RandomNumberGenerator.GetBytes(16);
    var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
    return $"pbkdf2${PasswordIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
}
bool VerifyPassword(string password, string stored)
{
    var parts = stored.Split('$');
    if (parts.Length != 4 || parts[0] != "pbkdf2" || !int.TryParse(parts[1], out var iterations)) return false;
    var expected = Convert.FromBase64String(parts[3]);
    return CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[2]), iterations, HashAlgorithmName.SHA256, expected.Length), expected);
}
string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
// Used to keep response time similar whether or not an account exists.
var dummyPasswordHash = HashPassword("not-a-real-password");

async Task SignInUser(HttpContext context, long id, string name, string email)
{
    var identity = new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.NameIdentifier, $"email:{id}"), new Claim(ClaimTypes.Name, name),
        new Claim(ClaimTypes.Email, email), new Claim("provider", "email")
    }, "UserCookie");
    await context.SignInAsync("UserCookie", new ClaimsPrincipal(identity));
}

async Task SendResetEmail(string to, string link)
{
    var host = Environment.GetEnvironmentVariable("SMTP_HOST");
    if (string.IsNullOrWhiteSpace(host))
    {
        // Without SMTP the link is only written to the log in development so it can be tested locally.
        if (app.Environment.IsDevelopment()) app.Logger.LogWarning("SMTP is not configured. Password reset link for {Email}: {Link}", to, link);
        else app.Logger.LogError("Password reset requested but SMTP_HOST is not configured, so no email was sent.");
        return;
    }
    try
    {
        var from = Environment.GetEnvironmentVariable("SMTP_FROM")?.Trim();
        if (string.IsNullOrWhiteSpace(from)) from = "hello@kindwell.care";
        using var client = new System.Net.Mail.SmtpClient(host, int.TryParse(Environment.GetEnvironmentVariable("SMTP_PORT"), out var port) ? port : 587) { EnableSsl = Environment.GetEnvironmentVariable("SMTP_SSL") != "false", Timeout = 15000 };
        if (Environment.GetEnvironmentVariable("SMTP_USER") is { Length: > 0 } user) client.Credentials = new System.Net.NetworkCredential(user, Environment.GetEnvironmentVariable("SMTP_PASSWORD"));
        using var message = new System.Net.Mail.MailMessage(from, to, "Reset your Kindwell password", $"We received a request to reset your Kindwell password.\n\nChoose a new password here (the link works for 1 hour):\n{link}\n\nIf you didn't ask for this, you can safely ignore this email.");
        await client.SendMailAsync(message);
    }
    catch (Exception ex) { app.Logger.LogError("Could not send the password reset email ({Type}).", ex.GetType().Name); }
}

async Task<JsonElement?> ReadJson(HttpContext context)
{
    if (context.Request.ContentLength > 4096) return null;
    try { using var document = await JsonDocument.ParseAsync(context.Request.Body); return document.RootElement.Clone(); }
    catch (JsonException) { return null; }
}
string Field(JsonElement? body, string name) => body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

app.MapPost("/api/auth/signup", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var body = await ReadJson(context);
    var name = Field(body, "name").Trim(); var email = Field(body, "email").Trim().ToLowerInvariant(); var password = Field(body, "password");
    if (name.Length is 0 or > 80) return Results.BadRequest(new { error = "Enter your name." });
    if (!IsValidEmail(email)) return Results.BadRequest(new { error = "Enter a valid email address." });
    if (password.Length is < 8 or > 128) return Results.BadRequest(new { error = "Use a password with at least 8 characters." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var insert = db.CreateCommand();
    insert.CommandText = "INSERT INTO users(email,name,password_hash,created_at) VALUES($e,$n,$p,$d); SELECT last_insert_rowid();";
    insert.Parameters.AddWithValue("$e", email); insert.Parameters.AddWithValue("$n", name);
    insert.Parameters.AddWithValue("$p", HashPassword(password)); insert.Parameters.AddWithValue("$d", DateTimeOffset.UtcNow.ToString("O"));
    long id;
    try { id = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture); }
    catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { return Results.BadRequest(new { error = "An account with this email already exists. Try logging in." }); }
    await SignInUser(context, id, name, email);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("auth");

app.MapPost("/api/auth/login", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var body = await ReadJson(context);
    var email = Field(body, "email").Trim().ToLowerInvariant(); var password = Field(body, "password");
    var adminEmail = builder.Configuration["ADMIN_EMAIL"]; var adminPassword = builder.Configuration["ADMIN_PASSWORD"];
    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword) && password.Length <= 128
        && SecureEquals(email, adminEmail.Trim().ToLowerInvariant()) && SecureEquals(password, adminPassword))
    {
        var adminIdentity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, adminEmail), new Claim(ClaimTypes.Role, "Administrator") }, CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(adminIdentity));
        return Results.Ok(new { ok = true, admin = true });
    }
    long id = 0; string? name = null, hash = null;
    if (password.Length <= 128)
    {
        await using var db = await OpenDatabase(cancellationToken);
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT id,name,password_hash FROM users WHERE email=$e";
        lookup.Parameters.AddWithValue("$e", email);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken)) { id = reader.GetInt64(0); name = reader.GetString(1); hash = reader.GetString(2); }
    }
    var valid = VerifyPassword(password.Length <= 128 ? password : "", hash ?? dummyPasswordHash) && hash is not null;
    if (!valid) return Results.Json(new { error = "That email and password don't match." }, statusCode: 401);
    await SignInUser(context, id, name!, email);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("auth");

app.MapPost("/api/auth/forgot", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var email = Field(await ReadJson(context), "email").Trim().ToLowerInvariant();
    if (!IsValidEmail(email)) return Results.BadRequest(new { error = "Enter a valid email address." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var lookup = db.CreateCommand();
    lookup.CommandText = "SELECT id FROM users WHERE email=$e";
    lookup.Parameters.AddWithValue("$e", email);
    if (await lookup.ExecuteScalarAsync(cancellationToken) is long userId)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        await using var insert = db.CreateCommand();
        insert.CommandText = "DELETE FROM password_resets WHERE user_id=$u OR expires_at<$now; INSERT INTO password_resets(user_id,token_hash,expires_at) VALUES($u,$h,$x)";
        insert.Parameters.AddWithValue("$u", userId); insert.Parameters.AddWithValue("$h", HashToken(token));
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); insert.Parameters.AddWithValue("$x", DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await SendResetEmail(email, $"{OAuthOrigin(context)}/reset-password?token={token}");
    }
    // The same answer is returned whether or not the account exists.
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("auth");

app.MapPost("/api/auth/reset", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var body = await ReadJson(context);
    var token = Field(body, "token"); var password = Field(body, "password");
    if (password.Length is < 8 or > 128) return Results.BadRequest(new { error = "Use a password with at least 8 characters." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var lookup = db.CreateCommand();
    lookup.CommandText = "SELECT id,user_id FROM password_resets WHERE token_hash=$h AND used=0 AND expires_at>$now";
    lookup.Parameters.AddWithValue("$h", HashToken(token)); lookup.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
    long resetId, userId;
    await using (var reader = await lookup.ExecuteReaderAsync(cancellationToken))
    {
        if (!await reader.ReadAsync(cancellationToken)) return Results.BadRequest(new { error = "This reset link is invalid or has expired. Please request a new one." });
        resetId = reader.GetInt64(0); userId = reader.GetInt64(1);
    }
    await using var update = db.CreateCommand();
    update.CommandText = "UPDATE users SET password_hash=$p WHERE id=$u; UPDATE password_resets SET used=1 WHERE user_id=$u";
    update.Parameters.AddWithValue("$p", HashPassword(password)); update.Parameters.AddWithValue("$u", userId);
    await update.ExecuteNonQueryAsync(cancellationToken);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("auth");

app.MapPost("/api/admin/login", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var expectedEmail = builder.Configuration["ADMIN_EMAIL"];
    var expectedPassword = builder.Configuration["ADMIN_PASSWORD"];
    if (string.IsNullOrWhiteSpace(expectedEmail) || string.IsNullOrWhiteSpace(expectedPassword)) return Results.Problem("Admin access is not configured. Set ADMIN_EMAIL and ADMIN_PASSWORD before signing in.", statusCode: 503);
    using var payload = await JsonDocument.ParseAsync(context.Request.Body);
    var email = payload.RootElement.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";
    var password = payload.RootElement.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";
    if (!SecureEquals(email.Trim(), expectedEmail.Trim()) || !SecureEquals(password, expectedPassword)) return Results.Unauthorized();
    var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, expectedEmail), new Claim(ClaimTypes.Role, "Administrator") }, CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("admin-login");

app.MapPost("/api/admin/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest();
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { ok = true });
}).RequireAuthorization("Administrator");

var admin = app.MapGroup("/api/admin").RequireAuthorization("Administrator");
admin.MapGet("/comments", async (int? page, CancellationToken cancellationToken) =>
{
    var currentPage = Math.Max(page ?? 1, 1);
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT c.id,f.title,f.slug,c.name,c.email,c.body,c.created_at,f.published,c.hidden,c.admin_reply
        FROM fundraiser_comments c JOIN fundraisers f ON f.id=c.fundraiser_id
        ORDER BY c.id DESC LIMIT 21 OFFSET $offset
        """;
    command.Parameters.AddWithValue("$offset", ((long)currentPage - 1) * 20);
    var comments = new List<AdminCommentResponse>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
        comments.Add(new AdminCommentResponse(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture), reader.GetInt64(7) == 1, reader.GetInt64(8) == 1, reader.GetString(9)));
    var hasMore = comments.Count > 20;
    if (hasMore) comments.RemoveAt(20);
    return Results.Ok(new { items = comments, page = currentPage, hasMore });
}).WithSummary("List comments for moderation");
admin.MapPut("/comments/{id:long}", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<CommentModerationInput>(cancellationToken);
    var reply = input?.Reply?.Trim() ?? "";
    if (reply.Length > 2000) return Results.BadRequest(new { error = "Keep the reply under 2,000 characters." });
    string email, name, campaign;
    await using var db = await OpenDatabase(cancellationToken);
    await using (var command = db.CreateCommand())
    {
        command.CommandText = """
            UPDATE fundraiser_comments SET hidden=$hidden,moderation_status=$status,admin_reply=$reply
            WHERE id=$id RETURNING email,name,(SELECT title FROM fundraisers WHERE id=fundraiser_comments.fundraiser_id)
            """;
        command.Parameters.AddWithValue("$hidden", input?.Hidden == true ? 1 : 0);
        command.Parameters.AddWithValue("$status", input?.Hidden == true ? "hidden" : "visible");
        command.Parameters.AddWithValue("$reply", reply);
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        email = reader.GetString(0); name = reader.GetString(1); campaign = reader.GetString(2);
    }
    if (reply.Length > 0 && IsValidEmail(email))
    {
        var sent = await SendNotificationEmail(email, $"A reply about your KindWell comment on {campaign}", $"Hello {name},\n\n{reply}\n\nThe KindWell Team.");
        return Results.Ok(new { ok = true, emailSent = sent });
    }
    return Results.Ok(new { ok = true, emailSent = false });
}).WithSummary("Hide or reply to a fundraiser comment");
admin.MapDelete("/comments/{id:long}", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "DELETE FROM fundraiser_comments WHERE id=$id";
    command.Parameters.AddWithValue("$id", id);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0 ? Results.NotFound() : Results.NoContent();
}).WithSummary("Delete a comment");
admin.MapGet("/messages", async (int? page, CancellationToken cancellationToken) =>
{
    var currentPage = Math.Max(page ?? 1, 1);
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id,name,email,subject,message,created_at,status,archived,admin_reply FROM contact_messages ORDER BY id DESC LIMIT 21 OFFSET $offset";
    command.Parameters.AddWithValue("$offset", ((long)currentPage - 1) * 20);
    var items = new List<object>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
        items.Add(new { id = reader.GetInt64(0), name = reader.GetString(1), email = reader.GetString(2), subject = reader.GetString(3), message = reader.GetString(4), createdAt = reader.GetString(5), status = reader.GetString(6), archived = reader.GetInt64(7) == 1, adminReply = reader.GetString(8) });
    var hasMore = items.Count > 20;
    return Results.Ok(new { items = items.Take(20), hasMore });
}).WithSummary("List contact messages");
admin.MapPut("/messages/{id:long}/status", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<ContactStatusInput>(cancellationToken);
    if (input?.Status is not ("unread" or "read" or "replied" or "archived")) return Results.BadRequest(new { error = "Choose unread, read, replied, or archived." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "UPDATE contact_messages SET status=$status,archived=CASE WHEN $status='archived' THEN 1 ELSE 0 END WHERE id=$id";
    command.Parameters.AddWithValue("$status", input.Status);
    command.Parameters.AddWithValue("$id", id);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0 ? Results.NotFound() : Results.Ok(new { ok = true });
});
admin.MapPost("/messages/{id:long}/reply", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<MessageReplyInput>(cancellationToken);
    var reply = input?.Message?.Trim() ?? "";
    if (reply.Length is < 1 or > 3000) return Results.BadRequest(new { error = "Write a reply of 1 to 3,000 characters." });
    string email, name, subject;
    await using var db = await OpenDatabase(cancellationToken);
    await using (var command = db.CreateCommand())
    {
        command.CommandText = "UPDATE contact_messages SET admin_reply=$reply,replied_at=$date,status='replied' WHERE id=$id RETURNING email,name,subject";
        command.Parameters.AddWithValue("$reply", reply);
        command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        email = reader.GetString(0); name = reader.GetString(1); subject = reader.GetString(2);
    }
    var emailSent = IsValidEmail(email) && await SendNotificationEmail(email, $"Re: {subject}", $"Hello {name},\n\n{reply}\n\nThe KindWell Team.");
    return Results.Ok(new { ok = true, emailSent });
});
admin.MapDelete("/messages/{id:long}", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "DELETE FROM contact_messages WHERE id=$id";
    command.Parameters.AddWithValue("$id", id);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0 ? Results.NotFound() : Results.NoContent();
}).WithSummary("Delete a contact message");
admin.MapGet("/start-requests", async (CancellationToken cancellationToken) =>
{
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id,category,beneficiary,reason,funds_plan,updates_plan,goal_usd,timeline,name,email,created_at FROM start_requests ORDER BY id DESC LIMIT 200";
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var rows = new List<object>();
    while (await reader.ReadAsync(cancellationToken))
        rows.Add(new { id = reader.GetInt64(0), category = reader.GetString(1), beneficiary = reader.GetString(2), reason = reader.GetString(3), fundsPlan = reader.GetString(4), updatesPlan = reader.GetString(5), goalUsd = reader.GetInt64(6), timeline = reader.GetString(7), name = reader.GetString(8), email = reader.GetString(9), createdAt = reader.GetString(10) });
    return Results.Ok(rows);
});
admin.MapGet("/applications", async (string? status, HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var allowedStatuses = new[] { "draft", "pending_review", "needs_information", "rejected", "published" };
    if (status is not null && !allowedStatuses.Contains(status, StringComparer.Ordinal))
        return Results.BadRequest(new { error = "Choose a valid application status." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT id,reference_code,name,email,title,category,beneficiary_name,beneficiary_country,target_amount_minor,target_currency,
               identity_status,status,created_at,submitted_at
        FROM fundraiser_applications
        WHERE ($status IS NULL OR status=$status)
        ORDER BY CASE status WHEN 'pending_review' THEN 0 WHEN 'needs_information' THEN 1 ELSE 2 END,submitted_at DESC,created_at DESC
        LIMIT 200
        """;
    command.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
    var items = new List<object>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
        items.Add(new
        {
            id = reader.GetInt64(0), reference = reader.GetString(1), name = reader.IsDBNull(2) ? "" : reader.GetString(2),
            email = reader.IsDBNull(3) ? "" : reader.GetString(3), title = reader.IsDBNull(4) ? "" : reader.GetString(4),
            category = reader.IsDBNull(5) ? "" : reader.GetString(5), beneficiary = reader.IsDBNull(6) ? "" : reader.GetString(6),
            beneficiaryCountry = reader.IsDBNull(7) ? "" : reader.GetString(7),
            targetAmount = reader.IsDBNull(8) ? (decimal?)null : reader.GetInt64(8) / 100m,
            currency = reader.IsDBNull(9) ? "" : reader.GetString(9), identityStatus = reader.GetString(10),
            status = reader.GetString(11), createdAt = reader.GetString(12), submittedAt = reader.IsDBNull(13) ? null : reader.GetString(13)
        });
    return Results.Ok(items);
});
admin.MapGet("/withdrawals", async (HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT w.id,w.fundraiser_id,f.title,w.fundraiser_link,w.phone,w.social_platform,w.social_handle,w.payment_method,w.payment_details,w.status,w.created_at
        FROM withdrawal_requests w JOIN fundraisers f ON f.id=w.fundraiser_id
        ORDER BY CASE w.status WHEN 'pending' THEN 0 ELSE 1 END,w.created_at DESC
        """;
    var items = new List<object>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
        items.Add(new
        {
            id = reader.GetInt64(0), fundraiserId = reader.GetInt64(1), title = reader.GetString(2),
            fundraiserLink = reader.GetString(3), phone = reader.GetString(4), socialPlatform = reader.GetString(5),
            socialHandle = reader.GetString(6), paymentMethod = reader.GetString(7), paymentDetails = reader.GetString(8),
            status = reader.GetString(9), createdAt = reader.GetString(10)
        });
    return Results.Ok(items);
});
admin.MapPost("/withdrawals/{id:long}/status", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    WithdrawalStatusInput? input;
    try { input = await context.Request.ReadFromJsonAsync<WithdrawalStatusInput>(cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Choose a valid status." }); }
    var status = input?.Status?.Trim() ?? "";
    if (status is not ("pending" or "approved" or "rejected"))
        return Results.BadRequest(new { error = "Choose a valid withdrawal status." });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "UPDATE withdrawal_requests SET status=$status WHERE id=$id";
    command.Parameters.AddWithValue("$status", status);
    command.Parameters.AddWithValue("$id", id);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0
        ? Results.NotFound()
        : Results.Ok(new { ok = true });
});
admin.MapGet("/applications/{id:long}", async (long id, HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT id,reference_code,name,country,address,phone,email,title,category,beneficiary_name,beneficiary_country,
               beneficiary_relationship,target_amount_minor,target_currency,short_description,story,identity_status,persona_inquiry_id,
               identity_number,identity_method,status,request_more_info,rejection_reason,fundraiser_id,created_at,updated_at,
               submitted_at,published_at,identity_redact_at,identity_redacted_at
        FROM fundraiser_applications WHERE id=$id
        """;
    command.Parameters.AddWithValue("$id", id);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    var application = new
    {
        id = reader.GetInt64(0), reference = reader.GetString(1), name = reader.IsDBNull(2) ? "" : reader.GetString(2),
        country = reader.IsDBNull(3) ? "" : reader.GetString(3), address = reader.IsDBNull(4) ? "" : reader.GetString(4),
        phone = reader.IsDBNull(5) ? "" : reader.GetString(5), email = reader.IsDBNull(6) ? "" : reader.GetString(6),
        title = reader.IsDBNull(7) ? "" : reader.GetString(7), category = reader.IsDBNull(8) ? "" : reader.GetString(8),
        beneficiaryName = reader.IsDBNull(9) ? "" : reader.GetString(9), beneficiaryCountry = reader.IsDBNull(10) ? "" : reader.GetString(10),
        beneficiaryRelationship = reader.IsDBNull(11) ? "" : reader.GetString(11),
        targetAmount = reader.IsDBNull(12) ? (decimal?)null : reader.GetInt64(12) / 100m,
        currency = reader.IsDBNull(13) ? "" : reader.GetString(13), shortDescription = reader.IsDBNull(14) ? "" : reader.GetString(14),
        story = reader.IsDBNull(15) ? "" : reader.GetString(15), identityStatus = reader.GetString(16),
        personaInquiryId = reader.IsDBNull(17) ? "" : reader.GetString(17), identityNumber = reader.IsDBNull(18) ? "" : reader.GetString(18),
        identityMethod = reader.IsDBNull(19) ? "" : reader.GetString(19), status = reader.GetString(20),
        requestMoreInfo = reader.IsDBNull(21) ? "" : reader.GetString(21), rejectionReason = reader.IsDBNull(22) ? "" : reader.GetString(22),
        fundraiserId = reader.IsDBNull(23) ? (long?)null : reader.GetInt64(23), createdAt = reader.GetString(24),
        updatedAt = reader.GetString(25), submittedAt = reader.IsDBNull(26) ? null : reader.GetString(26),
        publishedAt = reader.IsDBNull(27) ? null : reader.GetString(27),
        identityRedactAt = reader.IsDBNull(28) ? null : reader.GetString(28),
        identityRedactedAt = reader.IsDBNull(29) ? null : reader.GetString(29)
    };
    await reader.CloseAsync();
    var files = new List<object>();
    await using (var filesCommand = db.CreateCommand())
    {
        filesCommand.CommandText = "SELECT id,kind,original_name,content_type,created_at FROM fundraiser_application_files WHERE application_id=$id ORDER BY id";
        filesCommand.Parameters.AddWithValue("$id", id);
        await using var filesReader = await filesCommand.ExecuteReaderAsync(cancellationToken);
        while (await filesReader.ReadAsync(cancellationToken))
            files.Add(new { id = filesReader.GetInt64(0), kind = filesReader.GetString(1), name = filesReader.GetString(2), contentType = filesReader.GetString(3), createdAt = filesReader.GetString(4), url = $"/api/admin/applications/{id}/files/{filesReader.GetInt64(0)}" });
    }
    return Results.Ok(new { application, files });
});
admin.MapGet("/applications/{id:long}/files/{fileId:long}", async (long id, long fileId, HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT stored_name,original_name,content_type FROM fundraiser_application_files WHERE id=$file AND application_id=$application";
    command.Parameters.AddWithValue("$file", fileId);
    command.Parameters.AddWithValue("$application", id);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    var path = Path.Combine(privateApplicationFilesPath, Path.GetFileName(reader.GetString(0)));
    var name = reader.GetString(1);
    var contentType = reader.GetString(2);
    await reader.CloseAsync();
    if (!System.IO.File.Exists(path)) return Results.NotFound();
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(path, contentType, name);
});
admin.MapPost("/applications/{id:long}/request-info", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<ApplicationReviewInput>(cancellationToken);
    var note = input?.Message?.Trim() ?? "";
    if (note.Length is < 5 or > 2000) return Results.BadRequest(new { error = "Write a request between 5 and 2,000 characters." });
    string email, name, reference;
    await using var db = await OpenDatabase(cancellationToken);
    await using (var command = db.CreateCommand())
    {
        command.CommandText = "UPDATE fundraiser_applications SET status='needs_information',request_more_info=$message,updated_at=$date WHERE id=$id AND status IN ('pending_review','needs_information') RETURNING email,name,reference_code";
        command.Parameters.AddWithValue("$message", note);
        command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.Conflict(new { error = "This application is no longer awaiting review." });
        email = reader.GetString(0); name = reader.GetString(1); reference = reader.GetString(2);
    }
    await WriteApplicationAudit(db, id, "application", id, context.User.Identity?.Name ?? "administrator", "requested_information", note, cancellationToken);
    var emailSent = await SendNotificationEmail(email, "More information is needed for your KindWell fundraiser", $"Hello {name},\n\nOur team needs a little more information about your fundraiser application ({reference}):\n\n{note}\n\nPlease reply to this email or contact hello@kindwell.care.\n\nThe KindWell Team.");
    return Results.Ok(new { ok = true, emailSent });
});
admin.MapPost("/applications/{id:long}/reject", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<ApplicationReviewInput>(cancellationToken);
    var reason = input?.Message?.Trim() ?? "";
    if (reason.Length is < 5 or > 2000) return Results.BadRequest(new { error = "Write a reason between 5 and 2,000 characters." });
    string email, name, reference;
    await using var db = await OpenDatabase(cancellationToken);
    await using (var command = db.CreateCommand())
    {
        command.CommandText = "UPDATE fundraiser_applications SET status='rejected',rejection_reason=$reason,identity_redact_at=COALESCE(identity_redact_at,$redact),updated_at=$date WHERE id=$id AND status IN ('pending_review','needs_information') RETURNING email,name,reference_code";
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$redact", DateTimeOffset.UtcNow.AddDays(30).ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.Conflict(new { error = "This application is no longer awaiting review." });
        email = reader.GetString(0); name = reader.GetString(1); reference = reader.GetString(2);
    }
    await WriteApplicationAudit(db, id, "application", id, context.User.Identity?.Name ?? "administrator", "rejected", reason, cancellationToken);
    var emailSent = await SendNotificationEmail(email, "Update on your KindWell fundraiser application", $"Hello {name},\n\nThank you for submitting your fundraiser application ({reference}). After review, we aren't able to publish it at this time.\n\nReason: {reason}\n\nThe KindWell Team.");
    return Results.Ok(new { ok = true, emailSent });
});
admin.MapPost("/applications/{id:long}/publish", async (long id, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    string reference, name, email, title, summary, story, category, country, currency;
    long goal;
    var privateImages = new List<string>();
    await using var db = await OpenDatabase(cancellationToken);
    await using var transaction = await db.BeginTransactionAsync(cancellationToken);
    await using (var lookup = db.CreateCommand())
    {
        lookup.Transaction = (SqliteTransaction)transaction;
        lookup.CommandText = """
            SELECT a.reference_code,a.name,a.email,a.title,a.short_description,a.story,a.category,a.country,
                   a.target_amount_minor,a.target_currency,a.persona_inquiry_id
            FROM fundraiser_applications a
            WHERE a.id=$id AND a.status='pending_review' AND a.identity_status IN ('verified','manual_review')
              AND a.name IS NOT NULL AND a.email IS NOT NULL AND a.title IS NOT NULL AND a.short_description IS NOT NULL
              AND a.story IS NOT NULL AND a.category IS NOT NULL AND a.target_amount_minor IS NOT NULL
              AND (a.identity_status='verified' OR a.identity_method IS NOT NULL)
            """;
        lookup.Parameters.AddWithValue("$id", id);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.Conflict(new { error = "Only complete, identity-verified applications awaiting review can be published." });
        reference = reader.GetString(0); name = reader.GetString(1); email = reader.GetString(2); title = reader.GetString(3);
        summary = reader.GetString(4); story = reader.GetString(5); category = reader.GetString(6); country = reader.GetString(7);
        goal = reader.GetInt64(8);
        currency = reader.GetString(9);
        if (currency != "USD") return Results.Conflict(new { error = "This fundraiser model currently supports USD goals only." });
    }
    await using (var filesCommand = db.CreateCommand())
    {
        filesCommand.Transaction = (SqliteTransaction)transaction;
        filesCommand.CommandText = "SELECT stored_name FROM fundraiser_application_files WHERE application_id=$id AND kind IN ('beneficiary_photo','campaign_image') ORDER BY CASE kind WHEN 'beneficiary_photo' THEN 0 ELSE 1 END,id";
        filesCommand.Parameters.AddWithValue("$id", id);
        await using var filesReader = await filesCommand.ExecuteReaderAsync(cancellationToken);
        while (await filesReader.ReadAsync(cancellationToken)) privateImages.Add(filesReader.GetString(0));
    }

    string publicImage = "/community-1.jpg";
    var promotedImagePaths = new List<string>();
    var uploadFolder = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "uploads");
    Directory.CreateDirectory(uploadFolder);
    try
    {
        foreach (var privateImage in privateImages)
        {
            var privatePath = Path.Combine(privateApplicationFilesPath, Path.GetFileName(privateImage));
            if (!System.IO.File.Exists(privatePath))
            {
                foreach (var existingPromotedPath in promotedImagePaths)
                    if (System.IO.File.Exists(existingPromotedPath)) System.IO.File.Delete(existingPromotedPath);
                return Results.Conflict(new { error = "An uploaded campaign image is missing. Remove it from the application and upload it again." });
            }
            var promotedPath = Path.Combine(uploadFolder, $"application-{Guid.NewGuid():N}{Path.GetExtension(privateImage)}");
            System.IO.File.Copy(privatePath, promotedPath, false);
            promotedImagePaths.Add(promotedPath);
        }
        if (promotedImagePaths.Count > 0) publicImage = $"/uploads/{Path.GetFileName(promotedImagePaths[0])}";
        var slug = Slugify(title);
        if (slug.Length == 0) slug = "fundraiser";
        slug = $"{slug}-{reference[^8..].ToLowerInvariant()}";
        await using var insert = db.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT INTO fundraisers(slug,title,summary,story,image_url,goal,reported_raised,reported_donation_count,published,featured,
                                    created_at,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio)
            VALUES($slug,$title,$summary,$story,$image,$goal,0,0,1,0,$date,$category,$organizer,$location,'','')
            """;
        insert.Parameters.AddWithValue("$slug", slug);
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$summary", summary);
        insert.Parameters.AddWithValue("$story", story);
        insert.Parameters.AddWithValue("$image", publicImage);
        insert.Parameters.AddWithValue("$goal", goal);
        insert.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
        insert.Parameters.AddWithValue("$category", category);
        insert.Parameters.AddWithValue("$organizer", name);
        insert.Parameters.AddWithValue("$location", country);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await using var fundraiserIdCommand = db.CreateCommand();
        fundraiserIdCommand.Transaction = (SqliteTransaction)transaction;
        fundraiserIdCommand.CommandText = "SELECT last_insert_rowid()";
        var fundraiserId = Convert.ToInt64(await fundraiserIdCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        for (var imageIndex = 0; imageIndex < promotedImagePaths.Count; imageIndex++)
        {
            await using var photo = db.CreateCommand();
            photo.Transaction = (SqliteTransaction)transaction;
            photo.CommandText = "INSERT INTO fundraiser_photos(fundraiser_id,image_url,alt_text,sort_order) VALUES($fundraiser,$url,$alt,$sort)";
            photo.Parameters.AddWithValue("$fundraiser", fundraiserId);
            photo.Parameters.AddWithValue("$url", $"/uploads/{Path.GetFileName(promotedImagePaths[imageIndex])}");
            photo.Parameters.AddWithValue("$alt", title);
            photo.Parameters.AddWithValue("$sort", imageIndex);
            await photo.ExecuteNonQueryAsync(cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        await using var update = db.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = "UPDATE fundraiser_applications SET status='published',fundraiser_id=$fundraiser,published_at=$date,identity_redact_at=$redact,updated_at=$date WHERE id=$id AND status='pending_review' AND identity_status IN ('verified','manual_review')";
        update.Parameters.AddWithValue("$fundraiser", fundraiserId);
        update.Parameters.AddWithValue("$date", now.ToString("O"));
        update.Parameters.AddWithValue("$redact", now.AddDays(30).ToString("O"));
        update.Parameters.AddWithValue("$id", id);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            foreach (var promotedPath in promotedImagePaths)
                if (System.IO.File.Exists(promotedPath)) System.IO.File.Delete(promotedPath);
            return Results.Conflict(new { error = "This application changed before it could be published." });
        }
        await WriteApplicationAudit(db, id, "application", id, context.User.Identity?.Name ?? "administrator", "published", $"fundraiser_id={fundraiserId}; slug={slug}", cancellationToken, (SqliteTransaction)transaction);
        await transaction.CommitAsync(cancellationToken);
        var configuredPublicBase = app.Configuration["PUBLIC_BASE_URL"]?.Trim().TrimEnd('/');
        var publicBase = string.IsNullOrWhiteSpace(configuredPublicBase) ? "https://kindwell.care" : configuredPublicBase;
        var fundraiserLink = $"{publicBase}/fundraisers/{Uri.EscapeDataString(slug)}";
        var emailSent = await SendNotificationEmail(email, "Your KindWell fundraiser has been published", $"Hello {name},\n\nThank you for starting a fundraiser on KindWell. Your fundraiser, {title}, has been published and is now available here:\n\n{fundraiserLink}\n\nYou can share this link with supporters.\n\nThe KindWell Team.");
        return Results.Ok(new { ok = true, fundraiserId, slug, emailSent });
    }
    catch
    {
        foreach (var promotedPath in promotedImagePaths)
            if (System.IO.File.Exists(promotedPath)) System.IO.File.Delete(promotedPath);
        throw;
    }
});
admin.MapGet("/overview", async () =>
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT
          (SELECT COUNT(*) FROM fundraisers WHERE published=1),
          (SELECT COUNT(*) FROM fundraisers WHERE published=0),
          (SELECT COUNT(*) FROM donations WHERE status='succeeded'),
          (SELECT COALESCE(SUM(amount),0) FROM donations WHERE status='succeeded'),
          (SELECT COUNT(*) FROM donations WHERE status='pending'),
          (SELECT COUNT(*) FROM donations WHERE status='failed')
        """;
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return Results.Ok(new
    {
        publishedFundraisers = reader.GetInt64(0),
        draftFundraisers = reader.GetInt64(1),
        confirmedDonations = reader.GetInt64(2),
        confirmedGross = reader.GetInt64(3),
        pendingPayments = reader.GetInt64(4),
        failedPayments = reader.GetInt64(5)
    });
});
admin.MapGet("/reports", async (string? from, string? to) =>
{
    if (from is not null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "Start date must use YYYY-MM-DD format." });
    if (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "End date must use YYYY-MM-DD format." });
    if (from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
        return Results.BadRequest(new { error = "Start date must be on or before end date." });

    await using var db = await OpenDatabase();
    await using var summaryCommand = db.CreateCommand();
    summaryCommand.CommandText = """
        SELECT
          COUNT(CASE WHEN status='succeeded' THEN 1 END),
          (SELECT COALESCE(SUM(amount),0) FROM ledger_transactions
           WHERE ($from IS NULL OR date(occurred_at) >= $from)
             AND ($to IS NULL OR date(occurred_at) <= $to)),
          COUNT(CASE WHEN status='pending' THEN 1 END),
          COALESCE(SUM(CASE WHEN status='pending' THEN amount ELSE 0 END),0),
          COUNT(CASE WHEN status='failed' THEN 1 END),
          COALESCE(SUM(CASE WHEN status='failed' THEN amount ELSE 0 END),0)
        FROM donations
        WHERE ($from IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) >= $from)
          AND ($to IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) <= $to)
        """;
    summaryCommand.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    summaryCommand.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    await using var summaryReader = await summaryCommand.ExecuteReaderAsync();
    await summaryReader.ReadAsync();
    var summary = new
    {
        confirmedDonations = summaryReader.GetInt64(0),
        confirmedGross = summaryReader.GetInt64(1),
        pendingPayments = summaryReader.GetInt64(2),
        pendingAmount = summaryReader.GetInt64(3),
        failedPayments = summaryReader.GetInt64(4),
        failedAmount = summaryReader.GetInt64(5)
    };
    await summaryReader.CloseAsync();

    await using var dailyCommand = db.CreateCommand();
    dailyCommand.CommandText = """
        SELECT date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END),
          COUNT(CASE WHEN status='succeeded' THEN 1 END),
          COALESCE(SUM(CASE WHEN status='succeeded' THEN amount ELSE 0 END),0),
          COUNT(CASE WHEN status='pending' THEN 1 END),
          COUNT(CASE WHEN status='failed' THEN 1 END)
        FROM donations
        WHERE ($from IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) >= $from)
          AND ($to IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) <= $to)
        GROUP BY date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END)
        ORDER BY date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END)
        """;
    dailyCommand.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    dailyCommand.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    await using var dailyReader = await dailyCommand.ExecuteReaderAsync();
    var daily = new List<object>();
    while (await dailyReader.ReadAsync())
        daily.Add(new
        {
            date = dailyReader.GetString(0),
            confirmedDonations = dailyReader.GetInt64(1),
            confirmedGross = dailyReader.GetInt64(2),
            pendingPayments = dailyReader.GetInt64(3),
            failedPayments = dailyReader.GetInt64(4)
        });
    return Results.Ok(new { from, to, summary, daily });
});
admin.MapGet("/fundraisers", async () =>
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id,slug,title,summary,story,image_url,goal,raised+reported_raised,donation_count+reported_donation_count,published,featured,reported_raised,reported_donation_count,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio FROM fundraisers ORDER BY created_at DESC";
    await using var reader = await command.ExecuteReaderAsync();
    var campaigns = new List<object>();
    while (await reader.ReadAsync()) campaigns.Add(new { id = reader.GetInt64(0), slug = reader.GetString(1), title = reader.GetString(2), summary = reader.GetString(3), story = reader.GetString(4), image = reader.GetString(5), goal = reader.GetInt64(6), raised = reader.GetInt64(7), donations = reader.GetInt64(8), published = reader.GetInt64(9) == 1, featured = reader.GetInt64(10) == 1, reportedRaised = reader.GetInt64(11), reportedDonations = reader.GetInt64(12), category = reader.GetString(13), organizerName = reader.GetString(14), organizerLocation = reader.GetString(15), organizerProfileImage = reader.GetString(16), organizerBio = reader.GetString(17) });
    return Results.Ok(campaigns);
});
admin.MapGet("/donations", async (string? status, string? from, string? to, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default) =>
{
    if (status is not null && status is not ("pending" or "succeeded" or "failed"))
        return Results.BadRequest(new { error = "Choose a valid payment status." });
    if (from is not null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "Start date must use YYYY-MM-DD format." });
    if (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "End date must use YYYY-MM-DD format." });
    if (from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
        return Results.BadRequest(new { error = "Start date must be on or before end date." });

    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 100);
    await using var db = await OpenDatabase(cancellationToken);
    await using var countCommand = db.CreateCommand();
    countCommand.CommandText = """
        SELECT COUNT(*) FROM donations
        WHERE ($status IS NULL OR status=$status)
          AND ($from IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) >= $from)
          AND ($to IS NULL OR date(CASE WHEN status='succeeded' THEN COALESCE(paid_at,created_at) ELSE created_at END) <= $to)
        """;
    countCommand.Parameters.AddWithValue("$status", status is null ? DBNull.Value : status);
    countCommand.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    countCommand.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    var total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    var pages = (int)Math.Ceiling(total / (double)pageSize);
    page = Math.Min(page, Math.Max(1, pages));

    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT donations.id,fundraisers.title,donations.amount,donations.donor_name,donations.is_anonymous,
               donations.status,COALESCE(donations.paid_at,donations.created_at)
        FROM donations JOIN fundraisers ON fundraisers.id=donations.fundraiser_id
        WHERE ($status IS NULL OR donations.status=$status)
          AND ($from IS NULL OR date(CASE WHEN donations.status='succeeded' THEN COALESCE(donations.paid_at,donations.created_at) ELSE donations.created_at END) >= $from)
          AND ($to IS NULL OR date(CASE WHEN donations.status='succeeded' THEN COALESCE(donations.paid_at,donations.created_at) ELSE donations.created_at END) <= $to)
        ORDER BY COALESCE(donations.paid_at,donations.created_at) DESC,donations.id DESC
        LIMIT $limit OFFSET $offset
        """;
    command.Parameters.AddWithValue("$status", status is null ? DBNull.Value : status);
    command.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    command.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    command.Parameters.AddWithValue("$limit", pageSize);
    command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var donations = new List<object>();
    while (await reader.ReadAsync()) donations.Add(new { id = reader.GetInt64(0), campaign = reader.GetString(1), amount = reader.GetInt64(2), donor = reader.GetInt64(4) == 1 ? "Anonymous" : reader.GetString(3), status = reader.GetString(5), date = reader.GetString(6) });
    return Results.Ok(new { items = donations, page, pageSize, total, pages });
});
admin.MapGet("/ledger", async (string? from, string? to, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default) =>
{
    if (from is not null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "Start date must use YYYY-MM-DD format." });
    if (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        return Results.BadRequest(new { error = "End date must use YYYY-MM-DD format." });
    if (from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
        return Results.BadRequest(new { error = "Start date must be on or before end date." });

    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 100);
    await using var db = await OpenDatabase(cancellationToken);
    await using var countCommand = db.CreateCommand();
    countCommand.CommandText = """
        SELECT COUNT(*) FROM ledger_transactions
        WHERE ($from IS NULL OR date(occurred_at) >= $from)
          AND ($to IS NULL OR date(occurred_at) <= $to)
        """;
    countCommand.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    countCommand.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    var total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    var pages = (int)Math.Ceiling(total / (double)pageSize);
    page = Math.Min(page, Math.Max(1, pages));

    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT ledger_transactions.id,ledger_transactions.donation_id,fundraisers.title,
               ledger_transactions.currency,ledger_transactions.amount,ledger_transactions.occurred_at,
               ledger_transactions.provider_reference
        FROM ledger_transactions
        JOIN donations ON donations.id=ledger_transactions.donation_id
        JOIN fundraisers ON fundraisers.id=donations.fundraiser_id
        WHERE ($from IS NULL OR date(ledger_transactions.occurred_at) >= $from)
          AND ($to IS NULL OR date(ledger_transactions.occurred_at) <= $to)
        ORDER BY ledger_transactions.occurred_at DESC,ledger_transactions.id DESC
        LIMIT $limit OFFSET $offset
        """;
    command.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from);
    command.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to);
    command.Parameters.AddWithValue("$limit", pageSize);
    command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var entries = new List<object>();
    while (await reader.ReadAsync(cancellationToken))
    {
        entries.Add(new
        {
            id = reader.GetInt64(0),
            donationId = reader.GetInt64(1),
            campaign = reader.GetString(2),
            currency = reader.GetString(3),
            amount = reader.GetInt64(4),
            date = reader.GetString(5),
            providerReference = reader.IsDBNull(6) ? null : reader.GetString(6),
            debitAccount = "processor_clearing",
            creditAccount = "campaign_funds_payable"
        });
    }
    return Results.Ok(new { items = entries, page, pageSize, total, pages });
});
admin.MapPost("/fundraisers/{id:long}/updates", async (long id, HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<CampaignUpdateInput>();
    if (input is null || string.IsNullOrWhiteSpace(input.Title) || input.Title.Trim().Length > 120)
        return Results.BadRequest(new { error = "Add an update title of 1 to 120 characters." });
    if (string.IsNullOrWhiteSpace(input.Body) || input.Body.Trim().Length > 5000)
        return Results.BadRequest(new { error = "Add update text of 1 to 5,000 characters." });

    var createdAt = DateTimeOffset.UtcNow.ToString("O");
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = """
        INSERT INTO campaign_updates(fundraiser_id,title,body,created_at)
        SELECT id,$title,$body,$created_at FROM fundraisers WHERE id=$id
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$title", input.Title.Trim());
    command.Parameters.AddWithValue("$body", input.Body.Trim());
    command.Parameters.AddWithValue("$created_at", createdAt);
    if (await command.ExecuteNonQueryAsync() == 0) return Results.NotFound(new { error = "This fundraiser could not be found." });
    command.CommandText = "SELECT last_insert_rowid()";
    var updateId = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    return Results.Ok(new { id = updateId, title = input.Title.Trim(), body = input.Body.Trim(), date = createdAt });
});
admin.MapPost("/uploads", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var form = await context.Request.ReadFormAsync();
    var file = form.Files.GetFile("image");
    if (file is null || file.Length == 0 || file.Length > 8_000_000) return Results.BadRequest(new { error = "Choose an image smaller than 8 MB." });
    var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
    if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp")) return Results.BadRequest(new { error = "Use a JPG, PNG, or WebP image." });
    var fileName = $"{Guid.NewGuid():N}{extension}";
    var uploadFolder = Path.Combine(builder.Environment.WebRootPath ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot"), "uploads");
    Directory.CreateDirectory(uploadFolder);
    await using var output = System.IO.File.Create(Path.Combine(uploadFolder, fileName));
    await file.CopyToAsync(output);
    return Results.Ok(new { url = $"/uploads/{fileName}" });
});
admin.MapPost("/fundraisers", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<FundraiserInput>();
    var error = ValidateFundraiser(input);
    if (error is not null) return Results.BadRequest(new { error });
    var slug = Slugify(input!.Title);
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "INSERT INTO fundraisers(slug,title,summary,story,image_url,goal,reported_raised,reported_donation_count,published,featured,created_at,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio) VALUES($slug,$title,$summary,$story,$image,$goal,$reported_raised,$reported_donation_count,$published,$featured,$created,$category,$organizer_name,$organizer_location,$organizer_profile_image,$organizer_bio)";
    AddFundraiserParameters(command, input, slug);
    command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
    try { await command.ExecuteNonQueryAsync(); }
    catch (SqliteException) { return Results.Conflict(new { error = "A fundraiser with a similar title already exists." }); }
    return Results.Ok(new { slug });
});
admin.MapPut("/fundraisers/{id:long}", async (long id, HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var input = await context.Request.ReadFromJsonAsync<FundraiserInput>();
    var error = ValidateFundraiser(input);
    if (error is not null) return Results.BadRequest(new { error });
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = "UPDATE fundraisers SET title=$title,summary=$summary,story=$story,image_url=$image,goal=$goal,reported_raised=$reported_raised,reported_donation_count=$reported_donation_count,published=$published,featured=$featured,category=$category,organizer_name=$organizer_name,organizer_location=$organizer_location,organizer_profile_image=$organizer_profile_image,organizer_bio=$organizer_bio WHERE id=$id";
    AddFundraiserParameters(command, input!, Slugify(input!.Title));
    command.Parameters.AddWithValue("$id", id);
    if (await command.ExecuteNonQueryAsync() == 0) return Results.NotFound();
    return Results.Ok(new { ok = true });
});
admin.MapDelete("/fundraisers/{id:long}", async (long id, HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest();
    await using var db = await OpenDatabase();
    await using var donations = db.CreateCommand();
    donations.CommandText = "SELECT COUNT(*) FROM donations WHERE fundraiser_id=$id";
    donations.Parameters.AddWithValue("$id", id);
    if (Convert.ToInt64(await donations.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0)
        return Results.Conflict(new { error = "This fundraiser has donation records and cannot be deleted. Unpublish it to preserve its financial history." });
    await using var command = db.CreateCommand();
    command.CommandText = "DELETE FROM fundraisers WHERE id=$id";
    command.Parameters.AddWithValue("$id", id);
    return await command.ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.Ok(new { ok = true });
});

app.MapPost("/api/donations/checkout", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var apiKey = Environment.GetEnvironmentVariable("ONEPAY_API_KEY")?.Trim();
    var webhookSecret = Environment.GetEnvironmentVariable("ONEPAY_WEBHOOK_SECRET");
    var checkoutHost = Environment.GetEnvironmentVariable("ONEPAY_CHECKOUT_HOST")?.Trim().TrimEnd('.').ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(checkoutHost)) checkoutHost = "1pay.cx";
    if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(webhookSecret)
        || Uri.CheckHostName(checkoutHost) == UriHostNameType.Unknown || checkoutHost.Contains('/') || checkoutHost.Contains(':'))
        return Results.Problem("1pay.cx hosted checkout is not fully configured. Please try again later.", statusCode: 503);
    using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
    var root = payload.RootElement;
    var slug = root.TryGetProperty("slug", out var slugValue) ? slugValue.GetString()?.Trim() : null;
    var amount = root.TryGetProperty("amount", out var amountValue) && amountValue.TryGetInt64(out var parsedAmount) ? parsedAmount : 0;
    var currency = (root.TryGetProperty("currency", out var currencyValue) ? currencyValue.GetString() : null)?.Trim().ToUpperInvariant() ?? "USD";
    var donorName = root.TryGetProperty("name", out var nameValue) ? nameValue.GetString()?.Trim() ?? "" : "";
    var donorEmail = root.TryGetProperty("email", out var emailValue) ? emailValue.GetString()?.Trim() ?? "" : "";
    var anonymous = root.TryGetProperty("anonymous", out var anonymousValue) && anonymousValue.ValueKind == JsonValueKind.True;
    if (slug is null || donorName.Length > 80) return Results.BadRequest(new { error = "Check your details and try again." });
    if (!donationCurrencies.Contains(currency)) return Results.BadRequest(new { error = "That currency isn't available for donations." });
    if (!IsValidEmail(donorEmail)) return Results.BadRequest(new { error = "Enter a valid email address for your payment receipt." });

    RateSnapshot? rates = null;
    var unitsPerUsd = 1m;
    if (currency != "USD")
    {
        rates = await rateService.GetAsync(cancellationToken);
        if (rates is null || !rates.UnitsPerUsd.TryGetValue(currency, out unitsPerUsd))
            return Results.Problem("Exchange rates are temporarily unavailable for that currency. Please try USD or try again shortly.", statusCode: 503);
    }
    var usdCents = amount > 0 ? DonationMoney.ToUsdCents(amount, unitsPerUsd) : 0;
    if (usdCents < 100 || usdCents > 10000000) return Results.BadRequest(new { error = "Choose a gift worth between $1 and $100,000 USD." });

    var configuredOrigin = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
    var origin = configuredOrigin?.TrimEnd('/');
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var publicUri) || publicUri.Scheme != Uri.UriSchemeHttps
        || !string.IsNullOrEmpty(publicUri.UserInfo) || publicUri.AbsolutePath != "/" || !string.IsNullOrEmpty(publicUri.Query) || !string.IsNullOrEmpty(publicUri.Fragment))
        return Results.Problem("A public HTTPS PUBLIC_BASE_URL is required for 1pay.cx checkout and webhooks.", statusCode: 503);

    await using var db = await OpenDatabase(cancellationToken);
    await using var fundraiserCommand = db.CreateCommand();
    fundraiserCommand.CommandText = "SELECT id,title FROM fundraisers WHERE slug=$slug AND published=1";
    fundraiserCommand.Parameters.AddWithValue("$slug", slug);
    await using var fundraiserReader = await fundraiserCommand.ExecuteReaderAsync(cancellationToken);
    if (!await fundraiserReader.ReadAsync(cancellationToken)) return Results.NotFound(new { error = "This fundraiser is no longer available." });
    var fundraiserId = fundraiserReader.GetInt64(0);
    var title = fundraiserReader.GetString(1);
    await fundraiserReader.CloseAsync();

    var txRef = $"kw-{Guid.NewGuid():N}";
    await using var insert = db.CreateCommand();
    insert.CommandText = """
        INSERT INTO donations(fundraiser_id,amount,donor_name,is_anonymous,status,provider,provider_session_id,created_at,currency,original_amount_minor,exchange_rate,rate_fetched_at,        rate_source,provider_mode,donor_email)
                VALUES($id,$amount,$name,$anonymous,'pending',$provider,$tx_ref,$date,$currency,$original,$rate,$rate_at,$rate_source,$mode,$email);
        SELECT last_insert_rowid();
        """;
    insert.Parameters.AddWithValue("$id", fundraiserId);
    insert.Parameters.AddWithValue("$amount", usdCents);
    insert.Parameters.AddWithValue("$currency", currency);
    insert.Parameters.AddWithValue("$original", amount);
    insert.Parameters.AddWithValue("$rate", DonationMoney.FormatRate(unitsPerUsd));
    insert.Parameters.AddWithValue("$rate_at", rates is null ? DBNull.Value : rates.FetchedAt.ToString("O"));
    insert.Parameters.AddWithValue("$rate_source", rates is null ? DBNull.Value : rates.Source);
    insert.Parameters.AddWithValue("$mode", CurrentMode());
    insert.Parameters.AddWithValue("$provider", "onepay");
    insert.Parameters.AddWithValue("$name", donorName.Length == 0 ? "Kind donor" : donorName);
    insert.Parameters.AddWithValue("$anonymous", anonymous ? 1 : 0);
    insert.Parameters.AddWithValue("$tx_ref", txRef);
    insert.Parameters.AddWithValue("$email", donorEmail);
    insert.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
    var donationId = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

    try
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/payments")
        {
            Content = JsonContent.Create(new
            {
                amount = amount / 100m,
                currency,
                email = donorEmail,
                productName = $"Kindwell donation: {title}",
                reference = txRef,
                redirectUrl = $"{origin}/thank-you?tx_ref={txRef}",
                notifyUrl = $"{origin}/api/onepay/webhook",
                method = "card"
            })
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Add("Idempotency-Key", txRef);
        using var response = await onePayHttp.SendAsync(request, cancellationToken);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var data = result.RootElement;
        var transactionId = data.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
        var checkoutLink = data.TryGetProperty("url", out var urlValue) ? urlValue.GetString() : null;
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(transactionId)
            || !Uri.TryCreate(checkoutLink, UriKind.Absolute, out var checkoutUri)
            || checkoutUri.Scheme != Uri.UriSchemeHttps
            || !checkoutUri.Host.Equals(checkoutHost, StringComparison.OrdinalIgnoreCase)
            || !checkoutUri.IsDefaultPort || !string.IsNullOrEmpty(checkoutUri.UserInfo))
        {
            app.Logger.LogWarning("1pay.cx rejected checkout for {Currency} (HTTP {Status}).", currency, (int)response.StatusCode);
            throw new HttpRequestException("1pay.cx did not return a checkout link for the configured host.");
        }
        await using var save = db.CreateCommand();
        save.CommandText = "UPDATE donations SET provider_transaction_id=$tid WHERE id=$id";
        save.Parameters.AddWithValue("$tid", transactionId);
        save.Parameters.AddWithValue("$id", donationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
        return Results.Ok(new { url = checkoutLink, txRef, amount = amount / 100m, currency, campaign = title, provider = "1pay.cx" });
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
    {
        app.Logger.LogWarning(ex, "Could not create 1pay.cx checkout for {TxRef}.", txRef);
        return Results.Problem($"We couldn't confirm whether checkout was created. Contact support with reference {txRef} before trying again.", statusCode: 502);
    }
});

app.MapPost("/api/onepay/webhook", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var signingSecret = Environment.GetEnvironmentVariable("ONEPAY_WEBHOOK_SECRET");
    if (string.IsNullOrWhiteSpace(signingSecret)) return Results.Problem("1pay.cx webhook verification is not configured.", statusCode: 503);
    if (request.ContentLength > 65_536) return Results.BadRequest();
    string rawBody;
    using (var bodyReader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, true)) rawBody = await bodyReader.ReadToEndAsync(cancellationToken);
    if (rawBody.Length > 65_536) return Results.BadRequest();

    var signature = request.Headers["X-1Pay-Signature-v2"].ToString();
    var match = System.Text.RegularExpressions.Regex.Match(signature, "^t=([0-9]+),v1=([a-f0-9]{64})$");
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
        || timestamp < now - 300 || timestamp > now + 300)
        return Results.Unauthorized();
    var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), Encoding.UTF8.GetBytes($"{timestamp}.{rawBody}"))).ToLowerInvariant();
    if (!SecureEquals(match.Groups[2].Value, expected))
    {
        app.Logger.LogWarning("Rejected 1pay.cx webhook with an invalid signature.");
        return Results.Unauthorized();
    }

    string? eventName, transactionId;
    try
    {
        using var body = JsonDocument.Parse(rawBody);
        var root = body.RootElement;
        eventName = root.TryGetProperty("event", out var eventValue) && eventValue.ValueKind == JsonValueKind.String ? eventValue.GetString() : null;
        transactionId = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("paymentId", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
    }
    catch (JsonException) { return Results.BadRequest(); }
    if (eventName == "webhook.test") return Results.Ok();
    if (eventName != "payment.paid") return Results.Ok();
    if (string.IsNullOrWhiteSpace(transactionId)) return Results.BadRequest();

    string? txRef;
    await using (var db = await OpenDatabase(cancellationToken))
    {
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT provider_session_id FROM donations WHERE provider='onepay' AND provider_transaction_id=$id";
        lookup.Parameters.AddWithValue("$id", transactionId);
        txRef = await lookup.ExecuteScalarAsync(cancellationToken) as string;
    }
    if (string.IsNullOrWhiteSpace(txRef))
    {
        app.Logger.LogWarning("No donation found for 1pay.cx payment {PaymentId}.", transactionId);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
    var outcome = await ConfirmDonationPayment(txRef, cancellationToken);
    return outcome == "unverified" ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok();
});

app.MapPost("/api/paylio/webhook", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var txRef = request.Query["ref"].ToString();
    if (txRef.Length is 0 or > 100 || !txRef.StartsWith("kw-", StringComparison.Ordinal)) return Results.BadRequest();
    if (request.ContentLength > 65_536) return Results.BadRequest();
    string rawBody;
    using (var bodyReader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, true)) rawBody = await bodyReader.ReadToEndAsync(cancellationToken);
    if (rawBody.Length > 65_536) return Results.BadRequest();
    string? secret;
    await using (var db = await OpenDatabase(cancellationToken))
    {
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT provider_secret FROM donations WHERE provider='paylio' AND provider_session_id=$ref";
        lookup.Parameters.AddWithValue("$ref", txRef);
        secret = await lookup.ExecuteScalarAsync(cancellationToken) as string;
    }
    if (string.IsNullOrWhiteSpace(secret)) return Results.NotFound();
    var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
    if (!SecureEquals(request.Headers["X-PayLio-Signature"].ToString().Trim().ToLowerInvariant(), expected))
    {
        app.Logger.LogWarning("Rejected Paylio webhook with an invalid signature.");
        return Results.Unauthorized();
    }
    var outcome = await ConfirmDonationPayment(txRef, cancellationToken);
    return outcome == "unverified" ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok();
});

app.MapPost("/api/paymentwings/webhook", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var webhookKey = Environment.GetEnvironmentVariable("PAYMENTWINGS_WEBHOOK_KEY");
    if (string.IsNullOrWhiteSpace(webhookKey)) return Results.Problem("Webhook is not configured.", statusCode: 503);
    if (request.ContentLength > 65_536) return Results.BadRequest();
    string rawBody;
    using (var bodyReader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, true)) rawBody = await bodyReader.ReadToEndAsync(cancellationToken);
    if (rawBody.Length > 65_536) return Results.BadRequest();
    string? status, txn, metadata, signature;
    long timestamp;
    try
    {
        using var body = JsonDocument.Parse(rawBody);
        var root = body.RootElement;
        status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
        txn = root.TryGetProperty("txn", out var t) ? t.GetString() : null;
        metadata = root.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        signature = root.TryGetProperty("signature", out var sig) ? sig.GetString() : null;
        timestamp = root.TryGetProperty("timestamp", out var ts) && ts.TryGetInt64(out var parsedTs) ? parsedTs : 0;
    }
    catch (JsonException) { return Results.BadRequest(); }
    if (string.IsNullOrWhiteSpace(txn) || txn.Length > 100 || string.IsNullOrWhiteSpace(signature) || timestamp <= 0) return Results.BadRequest();
    // Paymentwings signs webhooks as md5(txn|timestamp|webhook_key).
    var expected = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{txn}|{timestamp}|{webhookKey}"))).ToLowerInvariant();
    if (!SecureEquals(signature.Trim().ToLowerInvariant(), expected))
    {
        app.Logger.LogWarning("Rejected Paymentwings webhook with an invalid signature.");
        return Results.Unauthorized();
    }
    // The payload is never trusted: the payment is re-fetched from Paymentwings before anything is recorded.
    var txRef = !string.IsNullOrWhiteSpace(metadata) && metadata.StartsWith("kw-", StringComparison.Ordinal) && metadata.Length <= 100 ? metadata : null;
    if (txRef is null)
    {
        await using var db = await OpenDatabase(cancellationToken);
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT provider_session_id FROM donations WHERE provider='paymentwings' AND provider_transaction_id=$txn";
        lookup.Parameters.AddWithValue("$txn", txn);
        txRef = await lookup.ExecuteScalarAsync(cancellationToken) as string;
    }
    if (string.IsNullOrWhiteSpace(txRef)) return Results.Ok();
    var outcome = await ConfirmDonationPayment(txRef, cancellationToken);
    return outcome == "unverified" ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok();
});

app.MapGet("/api/donations/status/{txRef}", async (string txRef, CancellationToken cancellationToken) =>
{
    if (txRef.Length > 100 || !txRef.StartsWith("kw-", StringComparison.Ordinal)) return Results.NotFound();
    var outcome = await ConfirmDonationPayment(txRef, cancellationToken);
    if (outcome != "succeeded") return Results.Ok(new { confirmed = false, failed = outcome == "failed" });
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT fundraisers.title,donations.amount,donations.currency,COALESCE(donations.original_amount_minor,donations.amount) FROM donations JOIN fundraisers ON fundraisers.id=donations.fundraiser_id WHERE donations.provider_session_id=$tx_ref AND donations.status='succeeded'";
    command.Parameters.AddWithValue("$tx_ref", txRef);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken) ? Results.Ok(new { confirmed = true, failed = false, campaign = reader.GetString(0), amount = reader.GetInt64(1), currency = reader.GetString(2), originalAmount = reader.GetInt64(3) }) : Results.Ok(new { confirmed = false, failed = false });
});

app.MapPost("/api/start-requests", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    if (context.Request.ContentLength > 20_000) return Results.BadRequest(new { error = "Your answers are too long." });
    JsonDocument payload;
    try { payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Check your answers and try again." }); }
    using (payload)
    {
        string Str(string name) => payload.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";
        var beneficiaries = new[] { "Myself", "My family", "A friend or someone I know", "A community or charity" };
        var timelines = new[] { "Right away", "Within a month", "Just exploring" };
        var category = Str("category"); var beneficiary = Str("beneficiary"); var reason = Str("reason");
        var fundsPlan = Str("fundsPlan"); var updatesPlan = Str("updatesPlan");
        var timeline = Str("timeline"); var name = Str("name"); var email = Str("email");
        var goal = payload.RootElement.TryGetProperty("goal", out var g) && g.TryGetInt64(out var parsedGoal) ? parsedGoal : 0;
        if (!fundraiserCategories.Contains(category, StringComparer.Ordinal)) return Results.BadRequest(new { error = "Choose what the fundraiser is for." });
        if (!beneficiaries.Contains(beneficiary, StringComparer.Ordinal)) return Results.BadRequest(new { error = "Choose who you are raising money for." });
        if (reason.Length is < 20 or > 2000) return Results.BadRequest(new { error = "Tell us a little more about why (20 to 2000 characters)." });
        if (fundsPlan.Length is < 20 or > 1500) return Results.BadRequest(new { error = "Describe how you plan to use the funds (20 to 1500 characters)." });
        if (updatesPlan.Length is < 20 or > 1000) return Results.BadRequest(new { error = "Describe how you plan to keep supporters updated (20 to 1000 characters)." });
        if (goal is < 1 or > 100_000_000) return Results.BadRequest(new { error = "Enter a goal between $1 and $100,000,000." });
        if (!timelines.Contains(timeline, StringComparer.Ordinal)) return Results.BadRequest(new { error = "Choose when you'd like to start." });
        if (name.Length is 0 or > 80) return Results.BadRequest(new { error = "Enter your name." });
        if (!IsValidEmail(email)) return Results.BadRequest(new { error = "Enter a valid email address." });
        await using var db = await OpenDatabase(cancellationToken);
        await using var insert = db.CreateCommand();
        insert.CommandText = "INSERT INTO start_requests(category,beneficiary,reason,funds_plan,updates_plan,goal_usd,timeline,name,email,created_at) VALUES($c,$b,$r,$f,$u,$g,$t,$n,$e,$d)";
        insert.Parameters.AddWithValue("$c", category); insert.Parameters.AddWithValue("$b", beneficiary); insert.Parameters.AddWithValue("$r", reason);
        insert.Parameters.AddWithValue("$f", fundsPlan); insert.Parameters.AddWithValue("$u", updatesPlan);
        insert.Parameters.AddWithValue("$g", goal); insert.Parameters.AddWithValue("$t", timeline); insert.Parameters.AddWithValue("$n", name);
        insert.Parameters.AddWithValue("$e", email); insert.Parameters.AddWithValue("$d", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return Results.Ok(new { ok = true });
    }
});

app.MapPost("/api/applications/draft", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var existing = await ReadCurrentApplication(context, cancellationToken);
    if (existing is not null) return Results.Ok(existing);

    var resumeToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resumeToken)));
    var reference = $"KW-{Guid.NewGuid():N}"[..15].ToUpperInvariant();
    var now = DateTimeOffset.UtcNow.ToString("O");
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "INSERT INTO fundraiser_applications(reference_code,resume_token_hash,status,current_step,created_at,updated_at) VALUES($reference,$token,'draft',1,$now,$now)";
    command.Parameters.AddWithValue("$reference", reference);
    command.Parameters.AddWithValue("$token", tokenHash);
    command.Parameters.AddWithValue("$now", now);
    await command.ExecuteNonQueryAsync(cancellationToken);
    context.Response.Cookies.Append("kindwell.application", resumeToken, new CookieOptions
    {
        HttpOnly = true,
        Secure = !app.Environment.IsDevelopment(),
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = TimeSpan.FromDays(30),
        IsEssential = true
    });
    return Results.Created("/api/applications/current", await ReadCurrentApplication(context, cancellationToken, resumeToken));
}).RequireRateLimiting("applications");

app.MapGet("/api/applications/current", async (HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var application = await ReadCurrentApplication(context, cancellationToken);
    return application is null ? Results.NotFound(new { error = "No saved fundraiser application was found." }) : Results.Ok(application);
});

app.MapPut("/api/applications/current", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    if (!context.Request.HasJsonContentType() || context.Request.ContentLength > 20_000) return Results.BadRequest(new { error = "Check your application and try again." });
    ApplicationStepInput? input;
    try { input = await context.Request.ReadFromJsonAsync<ApplicationStepInput>(cancellationToken); }
    catch (JsonException) { return Results.BadRequest(new { error = "Check your application and try again." }); }
    if (input is null || input.Step is < 1 or > 18) return Results.BadRequest(new { error = "Choose a valid application step." });

    var now = DateTimeOffset.UtcNow.ToString("O");
    await using var db = await OpenDatabase(cancellationToken);
    await using var status = db.CreateCommand();
    status.CommandText = "SELECT status,current_step FROM fundraiser_applications WHERE id=$id";
    status.Parameters.AddWithValue("$id", applicationId.Value);
    await using var statusReader = await status.ExecuteReaderAsync(cancellationToken);
    if (!await statusReader.ReadAsync(cancellationToken)) return Results.NotFound();
    if (statusReader.GetString(0) is not ("draft" or "needs_information")) return Results.Conflict(new { error = "This application has already been submitted." });
    var currentStep = statusReader.GetInt32(1);
    await statusReader.CloseAsync();
    if (input.Step > currentStep) return Results.Conflict(new { error = "Complete the previous step before continuing." });

    await using var update = db.CreateCommand();
    update.Parameters.AddWithValue("$id", applicationId.Value);
    update.Parameters.AddWithValue("$now", now);
    switch (input.Step)
    {
        case 1:
        {
            var name = input.Name?.Trim() ?? "";
            if (name.Length is < 2 or > 100) return Results.BadRequest(new { error = "Enter your full legal name (2 to 100 characters)." });
            update.CommandText = "UPDATE fundraiser_applications SET name=$name,current_step=MAX(current_step,2),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$name", name);
            break;
        }
        case 2:
        {
            var country = input.Country?.Trim() ?? "";
            if (country.Length is < 2 or > 100) return Results.BadRequest(new { error = "Choose your country of residence." });
            update.CommandText = "UPDATE fundraiser_applications SET country=$country,current_step=MAX(current_step,3),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$country", country);
            break;
        }
        case 3:
        {
            var address = input.Address?.Trim() ?? "";
            if (address.Length is < 5 or > 300) return Results.BadRequest(new { error = "Enter your full address (5 to 300 characters)." });
            update.CommandText = "UPDATE fundraiser_applications SET address=$address,current_step=MAX(current_step,4),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$address", address);
            break;
        }
        case 4:
        {
            var phone = input.Phone?.Trim() ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(phone, @"^\+?[0-9 ()-]{7,30}$")) return Results.BadRequest(new { error = "Enter a valid phone number with country code." });
            update.CommandText = "UPDATE fundraiser_applications SET phone=$phone,current_step=MAX(current_step,5),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$phone", phone);
            break;
        }
        case 5:
        {
            var email = input.Email?.Trim() ?? "";
            if (!IsValidEmail(email)) return Results.BadRequest(new { error = "Enter a valid email address." });
            update.CommandText = "UPDATE fundraiser_applications SET email=$email,current_step=MAX(current_step,6),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$email", email);
            break;
        }
        case 6:
        {
            var title = input.Title?.Trim() ?? "";
            if (title.Length is < 5 or > 100) return Results.BadRequest(new { error = "Enter a fundraiser title between 5 and 100 characters." });
            update.CommandText = "UPDATE fundraiser_applications SET title=$title,current_step=MAX(current_step,7),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$title", title);
            break;
        }
        case 7:
        {
            var category = input.Category?.Trim() ?? "";
            if (!applicationCategories.Contains(category, StringComparer.Ordinal)) return Results.BadRequest(new { error = "Choose one of the listed fundraiser categories." });
            update.CommandText = "UPDATE fundraiser_applications SET category=$category,current_step=MAX(current_step,8),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$category", category);
            break;
        }
        case 8:
        {
            var beneficiary = input.BeneficiaryName?.Trim() ?? "";
            if (beneficiary.Length is < 2 or > 100) return Results.BadRequest(new { error = "Enter the beneficiary's full name." });
            update.CommandText = "UPDATE fundraiser_applications SET beneficiary_name=$beneficiary,current_step=MAX(current_step,9),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$beneficiary", beneficiary);
            break;
        }
        case 9:
        {
            var country = input.BeneficiaryCountry?.Trim() ?? "";
            if (country.Length is < 2 or > 100) return Results.BadRequest(new { error = "Choose the beneficiary's country." });
            update.CommandText = "UPDATE fundraiser_applications SET beneficiary_country=$country,current_step=MAX(current_step,10),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$country", country);
            break;
        }
        case 10:
        {
            var relationship = input.BeneficiaryRelationship?.Trim() ?? "";
            if (!new[] { "Myself", "Family member", "Friend", "Organization", "Other" }.Contains(relationship, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Choose who you are raising funds for." });
            update.CommandText = "UPDATE fundraiser_applications SET beneficiary_relationship=$relationship,current_step=MAX(current_step,11),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$relationship", relationship);
            break;
        }
        case 11:
        {
            if (input.TargetAmount is null or < 1 or > 1_000_000) return Results.BadRequest(new { error = "Enter a target between 1 and 1,000,000." });
            var targetMinor = (long)(input.TargetAmount.Value * 100);
            update.CommandText = "UPDATE fundraiser_applications SET target_amount_minor=$target,target_currency='USD',current_step=MAX(current_step,12),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$target", targetMinor);
            break;
        }
        case 12:
        {
            var summary = input.ShortDescription?.Trim() ?? "";
            if (summary.Length is < 20 or > 220) return Results.BadRequest(new { error = "Write a short description of 20 to 220 characters." });
            update.CommandText = "UPDATE fundraiser_applications SET short_description=$summary,current_step=MAX(current_step,13),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$summary", summary);
            break;
        }
        case 13:
        {
            var story = input.Story?.Trim() ?? "";
            if (story.Length is < 100 or > 12000) return Results.BadRequest(new { error = "Write a fundraiser story of 100 to 12,000 characters." });
            update.CommandText = "UPDATE fundraiser_applications SET story=$story,current_step=MAX(current_step,14),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$story", story);
            break;
        }
        case 14 or 15 or 16:
            update.CommandText = "UPDATE fundraiser_applications SET current_step=MAX(current_step,$next),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$next", input.Step + 1);
            break;
        case 17:
        {
            var method = input.IdentityMethod?.Trim() ?? "";
            if (!new[] { "NNSC", "Government-issued ID" }.Contains(method, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Choose NNSC or government-issued ID." });
            update.CommandText = "UPDATE fundraiser_applications SET identity_method=$method,current_step=MAX(current_step,18),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$method", method);
            break;
        }
        case 18:
        {
            var method = input.IdentityMethod?.Trim() ?? "";
            var number = input.IdentityNumber?.Trim() ?? "";
            if (method.Equals("NNSC", StringComparison.OrdinalIgnoreCase) && number.Length is < 4 or > 80)
                return Results.BadRequest(new { error = "Enter a valid NNSC number." });
            if (method.Equals("Government-issued ID", StringComparison.OrdinalIgnoreCase) && number.Length > 80)
                return Results.BadRequest(new { error = "Keep the ID reference to 80 characters or fewer." });
            update.CommandText = "UPDATE fundraiser_applications SET identity_number=$number,identity_status='manual_review',current_step=MAX(current_step,19),updated_at=$now WHERE id=$id";
            update.Parameters.AddWithValue("$number", number);
            break;
        }
    }
    await update.ExecuteNonQueryAsync(cancellationToken);
    return Results.Ok(new { ok = true, currentStep = Math.Max(currentStep, input.Step + 1) });
}).RequireRateLimiting("applications");

app.MapPost("/api/applications/current/persona-link", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    var apiKey = Environment.GetEnvironmentVariable("PERSONA_API_KEY")?.Trim();
    var templateId = Environment.GetEnvironmentVariable("PERSONA_INQUIRY_TEMPLATE_ID")?.Trim();
    if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(templateId))
        return Results.Problem("Identity verification is not configured. Contact Kindwell support before submitting this application.", statusCode: 503);

    string reference;
    string? existingInquiry;
    string? existingLink;
    string? existingStatus;
    await using (var db = await OpenDatabase(cancellationToken))
    {
        await using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT reference_code,persona_inquiry_id,persona_hosted_url,identity_status,status FROM fundraiser_applications WHERE id=$id";
        lookup.Parameters.AddWithValue("$id", applicationId.Value);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        reference = reader.GetString(0);
        existingInquiry = reader.IsDBNull(1) ? null : reader.GetString(1);
        existingLink = reader.IsDBNull(2) ? null : reader.GetString(2);
        existingStatus = reader.GetString(3);
        if (reader.GetString(4) is not ("draft" or "needs_information")) return Results.Conflict(new { error = "This application has already been submitted." });
        if (!string.IsNullOrWhiteSpace(existingInquiry) && !string.IsNullOrWhiteSpace(existingLink))
            return Results.Ok(new { url = existingLink, identityStatus = existingStatus });
    }

    var payload = JsonContent.Create(new
    {
        data = new { attributes = new Dictionary<string, object> { ["inquiry-template-id"] = templateId, ["reference-id"] = reference } },
        meta = new Dictionary<string, object> { ["auto-create-one-time-link"] = true, ["expiration-after-create-interval-seconds"] = 86400 }
    });
    using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/inquiries") { Content = payload };
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
    request.Headers.Add("Persona-Version", "2023-01-05");
    request.Headers.Add("Idempotency-Key", reference);
    using var response = await personaHttp.SendAsync(request, cancellationToken);
    JsonDocument result;
    try { result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)); }
    catch (JsonException exception)
    {
        app.Logger.LogError(exception, "Persona returned an invalid response for fundraiser application {ApplicationReference} (HTTP {Status}).", reference, (int)response.StatusCode);
        return Results.Problem("We couldn't start identity verification. Please try again or contact Kindwell support.", statusCode: 502);
    }
    using (result)
    {
        var root = result.RootElement;
        var inquiryId = root.TryGetProperty("data", out var data) && data.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
        var hostedUrl = root.TryGetProperty("meta", out var meta) && meta.TryGetProperty("one-time-link", out var linkValue) ? linkValue.GetString() : null;
    if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(inquiryId) || !Uri.TryCreate(hostedUrl, UriKind.Absolute, out var hostedUri)
        || hostedUri.Scheme != Uri.UriSchemeHttps || !(hostedUri.Host.Equals("withpersona.com", StringComparison.OrdinalIgnoreCase) || hostedUri.Host.EndsWith(".withpersona.com", StringComparison.OrdinalIgnoreCase)))
    {
        app.Logger.LogError("Persona did not create an inquiry for fundraiser application {ApplicationReference} (HTTP {Status}).", reference, (int)response.StatusCode);
        return Results.Problem("We couldn't start identity verification. Please try again or contact Kindwell support.", statusCode: 502);
    }

    await using (var db = await OpenDatabase(cancellationToken))
    await using (var update = db.CreateCommand())
    {
        update.CommandText = "UPDATE fundraiser_applications SET persona_inquiry_id=$inquiry,persona_hosted_url=$url,identity_status='pending',current_step=MAX(current_step,7),updated_at=$now WHERE id=$id AND status IN ('draft','needs_information')";
        update.Parameters.AddWithValue("$inquiry", inquiryId);
        update.Parameters.AddWithValue("$url", hostedUri.AbsoluteUri);
        update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        update.Parameters.AddWithValue("$id", applicationId.Value);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return Results.Conflict(new { error = "This application changed while verification was being started. Refresh and try again." });
    }
    return Results.Ok(new { url = hostedUri.AbsoluteUri, identityStatus = "pending" });
    }
}).RequireRateLimiting("applications");

app.MapPost("/api/applications/current/submit", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    string reference, email, name;
    await using (var db = await OpenDatabase(cancellationToken))
    await using (var command = db.CreateCommand())
    {
        command.CommandText = """
            SELECT reference_code,name,country,phone,email,title,category,beneficiary_name,beneficiary_country,
                   target_amount_minor,target_currency,short_description,story,identity_status,status,address,
                   beneficiary_relationship,identity_number,identity_method,
                   (SELECT COUNT(*) FROM fundraiser_application_files WHERE application_id=$id AND kind='government_id'),
                   (SELECT COUNT(*) FROM fundraiser_application_files WHERE application_id=$id AND kind='beneficiary_photo'),
                   (SELECT COUNT(*) FROM fundraiser_application_files WHERE application_id=$id AND kind='organizer_photo'),
                   (SELECT COUNT(*) FROM fundraiser_application_files WHERE application_id=$id AND kind='profile_photo')
            FROM fundraiser_applications WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", applicationId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        reference = reader.GetString(0);
        name = reader.IsDBNull(1) ? "" : reader.GetString(1);
        email = reader.IsDBNull(4) ? "" : reader.GetString(4);
        if (reader.GetString(14) is not ("draft" or "needs_information")) return Results.Conflict(new { error = "This application has already been submitted.", reference });
        var identityMethod = reader.IsDBNull(18) ? "" : reader.GetString(18);
        var hasGovernmentId = reader.GetInt64(19) > 0;
        var hasRequiredPhotos = reader.GetInt64(20) > 0 && reader.GetInt64(21) > 0 && reader.GetInt64(22) > 0;
        var identityComplete = reader.GetString(13) == "manual_review"
            && ((identityMethod.Equals("NNSC", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(reader.IsDBNull(17) ? null : reader.GetString(17)))
                || (identityMethod.Equals("Government-issued ID", StringComparison.OrdinalIgnoreCase) && hasGovernmentId));
        if (name.Length < 2 || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(15) || reader.IsDBNull(16)
            || !IsValidEmail(email)
            || reader.IsDBNull(5) || reader.IsDBNull(6) || reader.IsDBNull(7) || reader.IsDBNull(8)
            || reader.IsDBNull(9) || reader.IsDBNull(10) || reader.IsDBNull(11) || reader.IsDBNull(12)
            || !identityComplete || !hasRequiredPhotos)
            return Results.BadRequest(new { error = "Complete every step, upload all required photos, and provide identity information before submitting." });
    }

    var submittedAt = DateTimeOffset.UtcNow.ToString("O");
    await using (var db = await OpenDatabase(cancellationToken))
    await using (var command = db.CreateCommand())
    {
        command.CommandText = "UPDATE fundraiser_applications SET status='pending_review',request_more_info=NULL,submitted_at=$date,updated_at=$date WHERE id=$id AND status IN ('draft','needs_information') AND identity_status='manual_review'";
        command.Parameters.AddWithValue("$date", submittedAt);
        command.Parameters.AddWithValue("$id", applicationId.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return Results.Conflict(new { error = "This application could not be submitted. Refresh and try again." });
        await WriteApplicationAudit(db, applicationId.Value, "application", applicationId.Value, context.User.Identity?.Name ?? "applicant", "submitted", reference, cancellationToken);
    }
    var emailSent = await SendNotificationEmail(email, "We received your KindWell fundraiser application", $"Hello {name},\n\nThank you for choosing KindWell. Your fundraiser application ({reference}) has been received and is pending review. We will email you when there is an update.\n\nThe KindWell Team.");
    return Results.Ok(new { ok = true, reference, submittedAt, emailSent });
}).RequireRateLimiting("applications");

app.MapPost("/api/applications/current/files", async (HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    var bodySize = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = 5_300_000;
    if (context.Request.ContentLength is > 5_300_000) return Results.BadRequest(new { error = "Choose an image smaller than 5 MB." });
    if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "Choose an image to upload." });
    var form = await context.Request.ReadFormAsync(cancellationToken);
    var file = form.Files.GetFile("image");
    var kind = form["kind"].ToString().Trim();
    var allowedKinds = new[] { "campaign_image", "beneficiary_photo", "organizer_photo", "profile_photo", "government_id" };
    if (!allowedKinds.Contains(kind, StringComparer.Ordinal))
        return Results.BadRequest(new { error = "Choose a valid application image type." });
    if (file is null || file.Length is < 1 or > 5_000_000) return Results.BadRequest(new { error = "Choose an image smaller than 5 MB." });
    var contentType = file.ContentType.ToLowerInvariant();
    var extension = contentType switch { "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", _ => null };
    if (extension is null) return Results.BadRequest(new { error = "Use a JPG, PNG, or WebP image." });
    if (string.IsNullOrWhiteSpace(file.FileName) || file.FileName.Length > 180) return Results.BadRequest(new { error = "Choose an image with a shorter file name." });

    await using (var db = await OpenDatabase(cancellationToken))
    await using (var check = db.CreateCommand())
    {
        check.CommandText = "SELECT status,(SELECT COUNT(*) FROM fundraiser_application_files WHERE application_id=$id) FROM fundraiser_applications WHERE id=$id";
        check.Parameters.AddWithValue("$id", applicationId.Value);
        await using var reader = await check.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        if (reader.GetString(0) is not ("draft" or "needs_information")) return Results.Conflict(new { error = "Files cannot be changed after submission." });
        if (reader.GetInt64(1) >= 5) return Results.BadRequest(new { error = "You can add up to five application images." });
    }

    var storedName = $"{Guid.NewGuid():N}{extension}";
    var storedPath = Path.Combine(privateApplicationFilesPath, storedName);
    try
    {
        await using (var source = file.OpenReadStream())
        {
            var signature = new byte[12];
            var read = await source.ReadAsync(signature, cancellationToken);
            var validImage = contentType switch
            {
                "image/jpeg" => read >= 3 && signature[0] == 0xFF && signature[1] == 0xD8 && signature[2] == 0xFF,
                "image/png" => read >= 8 && signature.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                "image/webp" => read >= 12 && Encoding.ASCII.GetString(signature, 0, 4) == "RIFF" && Encoding.ASCII.GetString(signature, 8, 4) == "WEBP",
                _ => false
            };
            if (!validImage) return Results.BadRequest(new { error = "The selected file is not a valid JPG, PNG, or WebP image." });
            source.Position = 0;
            await using var output = new FileStream(storedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(output, cancellationToken);
        }
        await using var db = await OpenDatabase(cancellationToken);
        await using var insert = db.CreateCommand();
        insert.CommandText = "INSERT INTO fundraiser_application_files(application_id,kind,stored_name,original_name,content_type,created_at) SELECT $id,$kind,$stored,$name,$type,$date WHERE EXISTS(SELECT 1 FROM fundraiser_applications WHERE id=$id AND status IN ('draft','needs_information'))";
        insert.Parameters.AddWithValue("$id", applicationId.Value);
        insert.Parameters.AddWithValue("$kind", kind);
        insert.Parameters.AddWithValue("$stored", storedName);
        insert.Parameters.AddWithValue("$name", Path.GetFileName(file.FileName));
        insert.Parameters.AddWithValue("$type", contentType);
        insert.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            if (File.Exists(storedPath)) File.Delete(storedPath);
            return Results.Conflict(new { error = "This application has changed. Refresh and try again." });
        }
        await using var lastId = db.CreateCommand();
        lastId.CommandText = "SELECT last_insert_rowid()";
        var id = Convert.ToInt64(await lastId.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return Results.Ok(new { id, kind, name = Path.GetFileName(file.FileName), contentType, url = $"/api/applications/current/files/{id}" });
    }
    catch
    {
        if (File.Exists(storedPath)) File.Delete(storedPath);
        throw;
    }
}).RequireRateLimiting("applications");

app.MapGet("/api/applications/current/files/{fileId:long}", async (long fileId, HttpContext context, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT stored_name,original_name,content_type FROM fundraiser_application_files WHERE id=$file AND application_id=$application";
    command.Parameters.AddWithValue("$file", fileId);
    command.Parameters.AddWithValue("$application", applicationId.Value);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
    var path = Path.Combine(privateApplicationFilesPath, Path.GetFileName(reader.GetString(0)));
    var name = reader.GetString(1);
    var contentType = reader.GetString(2);
    await reader.CloseAsync();
    if (!System.IO.File.Exists(path)) return Results.NotFound();
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(path, contentType, name);
});

app.MapDelete("/api/applications/current/files/{fileId:long}", async (long fileId, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    if (!await IsValidRequestToken(context, antiforgery)) return Results.BadRequest(new { error = "Please refresh and try again." });
    var applicationId = await GetCurrentApplicationId(context, cancellationToken);
    if (applicationId is null) return Results.Unauthorized();
    string? storedName;
    await using (var db = await OpenDatabase(cancellationToken))
    await using (var command = db.CreateCommand())
    {
        command.CommandText = "DELETE FROM fundraiser_application_files WHERE id=$file AND application_id=$application AND EXISTS(SELECT 1 FROM fundraiser_applications WHERE id=$application AND status IN ('draft','needs_information')) RETURNING stored_name";
        command.Parameters.AddWithValue("$file", fileId);
        command.Parameters.AddWithValue("$application", applicationId.Value);
        storedName = await command.ExecuteScalarAsync(cancellationToken) as string;
    }
    if (storedName is null) return Results.NotFound();
    var path = Path.Combine(privateApplicationFilesPath, Path.GetFileName(storedName));
    if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
    return Results.NoContent();
});

app.MapPost("/api/persona/webhook", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var secret = Environment.GetEnvironmentVariable("PERSONA_WEBHOOK_SECRET");
    if (string.IsNullOrWhiteSpace(secret)) return Results.Problem("Persona webhook verification is not configured.", statusCode: 503);
    var bodySize = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = 65_536;
    if (request.ContentLength > 65_536) return Results.BadRequest();
    string rawBody;
    using (var bodyReader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, true)) rawBody = await bodyReader.ReadToEndAsync(cancellationToken);
    if (rawBody.Length > 65_536) return Results.BadRequest();

    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var signatureValid = false;
    foreach (var signatureSet in request.Headers["Persona-Signature"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
    {
        string? timestampText = null;
        string? suppliedSignature = null;
        foreach (var part in signatureSet.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2) continue;
            if (pair[0] == "t" && timestampText is null) timestampText = pair[1];
            else if (pair[0] == "v1" && suppliedSignature is null) suppliedSignature = pair[1];
            else if (pair[0] is "t" or "v1") { timestampText = null; suppliedSignature = null; break; }
        }
        if (timestampText is null || suppliedSignature is null
            || !long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
            || timestamp < now - 300 || timestamp > now + 300) continue;
        var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestampText}.{rawBody}"))).ToLowerInvariant();
        if (SecureEquals(suppliedSignature, expected)) { signatureValid = true; break; }
    }
    if (!signatureValid) return Results.Unauthorized();

    string? eventId = null, eventName = null, inquiryId = null, inquiryStatus = null;
    try
    {
        using var payload = JsonDocument.Parse(rawBody);
        if (payload.RootElement.TryGetProperty("data", out var eventData) && eventData.TryGetProperty("id", out var eventIdValue)) eventId = eventIdValue.GetString();
        if (payload.RootElement.TryGetProperty("data", out eventData) && eventData.TryGetProperty("attributes", out var eventAttributes))
        {
            if (eventAttributes.TryGetProperty("name", out var nameValue)) eventName = nameValue.GetString();
            if (eventAttributes.TryGetProperty("payload", out var eventPayload)
                && eventPayload.TryGetProperty("data", out var inquiryData)
                && inquiryData.TryGetProperty("id", out var inquiryIdValue))
            {
                inquiryId = inquiryIdValue.GetString();
                if (inquiryData.TryGetProperty("attributes", out var inquiryAttributes) && inquiryAttributes.TryGetProperty("status", out var statusValue))
                    inquiryStatus = statusValue.GetString();
            }
        }
    }
    catch (JsonException) { return Results.BadRequest(); }
    if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventName) || string.IsNullOrWhiteSpace(inquiryId)) return Results.BadRequest();

    var status = (inquiryStatus ?? eventName.Split('.').Last()).ToLowerInvariant() switch
    {
        "approved" => "verified",
        "declined" or "failed" => "failed",
        "needs_review" or "needs-review" => "needs_information",
        "completed" or "pending" or "created" or "started" => "pending",
        _ => "pending"
    };
    await using var db = await OpenDatabase(cancellationToken);
    await using var transaction = await db.BeginTransactionAsync(cancellationToken);
    await using var record = db.CreateCommand();
    record.Transaction = (SqliteTransaction)transaction;
    record.CommandText = "INSERT OR IGNORE INTO persona_webhook_events(event_id,created_at) VALUES($event,$date)";
    record.Parameters.AddWithValue("$event", eventId);
    record.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
    if (await record.ExecuteNonQueryAsync(cancellationToken) == 0) return Results.Ok();
    await using var update = db.CreateCommand();
    update.Transaction = (SqliteTransaction)transaction;
    update.CommandText = "UPDATE fundraiser_applications SET identity_status=$status,updated_at=$date WHERE persona_inquiry_id=$inquiry AND status IN ('draft','needs_information','pending_review')";
    update.Parameters.AddWithValue("$status", status);
    update.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
    update.Parameters.AddWithValue("$inquiry", inquiryId);
    await update.ExecuteNonQueryAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.Ok();
});

app.MapGet("/api/rates", async (HttpContext context, CancellationToken cancellationToken) =>
{
    var snapshot = await rateService.GetAsync(cancellationToken);
    var country = CurrencyRules.DetectCountry(context.Request.Headers, await geoIp.CountryAsync(context, cancellationToken));
    var suggested = CurrencyRules.CurrencyForCountry(country);
    if (!donationCurrencies.Contains(suggested)) suggested = "USD";
    // Currencies without a usable rate are not offered, except USD which needs no conversion.
    var offered = donationCurrencies.Where(code => code == "USD" || (snapshot?.UnitsPerUsd.ContainsKey(code) ?? false)).ToList();
    if (!offered.Contains(suggested)) suggested = "USD";
    return Results.Ok(new
    {
        baseCurrency = "USD",
        country,
        suggestedCurrency = suggested,
        available = snapshot is not null,
        stale = snapshot?.Stale ?? false,
        updatedAt = snapshot?.FetchedAt,
        providerUpdatedAt = snapshot?.ProviderUpdatedAt,
        source = snapshot?.Source,
        currencies = offered.Select(code => new { code, unitsPerUsd = code == "USD" ? "1" : DonationMoney.FormatRate(snapshot!.UnitsPerUsd[code]) })
    });
});

admin.MapGet("/finance", async (string? mode, CancellationToken cancellationToken) =>
{
    var scope = ResolveMode(mode);
    if (scope.Invalid) return Results.BadRequest(new { error = "Mode must be test, live or all." });
    await using var db = await OpenDatabase(cancellationToken);
    const string confirmed = "status='succeeded' AND ($mode IS NULL OR provider_mode=$mode)";
    const string paidDate = "date(COALESCE(paid_at,created_at))";
    async Task<List<object?[]>> Rows(string sql, int columns)
    {
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$mode", scope.Filter is null ? DBNull.Value : scope.Filter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new object?[columns];
            for (var i = 0; i < columns; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
    long Number(object? value) => value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    var lifetime = (await Rows($"SELECT COALESCE(SUM(amount),0),COUNT(*) FROM donations WHERE {confirmed}", 2))[0];
    var today = (await Rows($"SELECT COALESCE(SUM(amount),0),COUNT(*) FROM donations WHERE {confirmed} AND {paidDate}=date('now')", 2))[0];
    var week = (await Rows($"SELECT COALESCE(SUM(amount),0),COUNT(*) FROM donations WHERE {confirmed} AND {paidDate}>=date('now','-6 days')", 2))[0];
    var months = await Rows($"SELECT substr(COALESCE(paid_at,created_at),1,7),SUM(amount),COUNT(*) FROM donations WHERE {confirmed} GROUP BY 1 ORDER BY 1 DESC LIMIT 12", 3);
    var currencies = await Rows($"SELECT currency,COUNT(*),SUM(COALESCE(original_amount_minor,amount)),SUM(amount),COALESCE(SUM(provider_fee_minor),0),COUNT(provider_fee_minor) FROM donations WHERE {confirmed} GROUP BY currency ORDER BY SUM(amount) DESC", 6);
    var statuses = await Rows("SELECT status,COUNT(*) FROM donations WHERE ($mode IS NULL OR provider_mode=$mode) GROUP BY status", 2);
    var settlements = await Rows($"SELECT COALESCE(settlement_currency,'unreported'),SUM(settled_amount_minor),COUNT(*) FROM donations WHERE {confirmed} AND settled_amount_minor IS NOT NULL GROUP BY 1 ORDER BY 1", 3);
    var snapshot = await rateService.GetAsync(cancellationToken);
    long StatusCount(string name) => Number(statuses.FirstOrDefault(row => (string?)row[0] == name)?[1]);
    return Results.Ok(new
    {
        mode = scope.Filter ?? "all",
        configuredMode = CurrentMode(),
        note = "usdEquivalent values are estimates: the donor's currency amount multiplied by the exchange rate recorded when checkout started. They are not money converted or received in USD. Settlement figures are reported by the payment provider when available.",
        lifetime = new { usdEquivalent = Number(lifetime[0]), count = Number(lifetime[1]) },
        today = new { usdEquivalent = Number(today[0]), count = Number(today[1]) },
        last7Days = new { usdEquivalent = Number(week[0]), count = Number(week[1]) },
        months = months.Select(row => new { month = (string?)row[0], usdEquivalent = Number(row[1]), count = Number(row[2]) }),
        byCurrency = currencies.Select(row => new { currency = (string?)row[0], count = Number(row[1]), originalMinor = Number(row[2]), usdEquivalent = Number(row[3]), providerFeesMinor = Number(row[4]), transactionsWithFeeData = Number(row[5]) }),
        statuses = new { succeeded = StatusCount("succeeded"), pending = StatusCount("pending"), failed = StatusCount("failed"), refunded = StatusCount("refunded") },
        settlements = settlements.Select(row => new { currency = (string?)row[0], settledMinor = Number(row[1]), count = Number(row[2]) }),
        rates = new
        {
            available = snapshot is not null,
            stale = snapshot?.Stale ?? false,
            updatedAt = snapshot?.FetchedAt,
            providerUpdatedAt = snapshot?.ProviderUpdatedAt,
            source = snapshot?.Source,
            cacheMinutes = rateCacheMinutes,
            maxStaleHours = rateMaxStaleHours
        },
        currencyConversion = new
        {
            enabled = false,
            explanation = "Kindwell only records USD equivalents. It never converts or trades funds. Settlement currency and any conversion are governed by your payment provider."
        }
    });
});

admin.MapGet("/finance/payments", async (string? q, string? status, string? currency, string? mode, string? from, string? to, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default) =>
{
    var filter = ParsePaymentFilter(q, status, currency, mode, from, to);
    if (filter.Error is not null) return Results.BadRequest(new { error = filter.Error });
    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 100);
    var result = await QueryPayments(filter, pageSize, (page - 1) * pageSize, cancellationToken);
    var pages = Math.Max(1, (int)Math.Ceiling(result.Total / (double)pageSize));
    return Results.Ok(new { items = result.Rows, page, pageSize, total = result.Total, pages });
});

admin.MapGet("/finance/export.csv", async (string? q, string? status, string? currency, string? mode, string? from, string? to, CancellationToken cancellationToken) =>
{
    var filter = ParsePaymentFilter(q, status, currency, mode, from, to);
    if (filter.Error is not null) return Results.BadRequest(new { error = filter.Error });
    var result = await QueryPayments(filter, 50000, 0, cancellationToken);
    string Cell(string? value)
    {
        value ??= "";
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return value.Contains(',') || value.Contains('"') || value.Contains('\n') ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
    string Major(long? minor) => minor is null ? "" : (minor.Value / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    var csv = new StringBuilder("date_utc,reference,paymentwings_id,mode,status,campaign,donor,original_amount,original_currency,exchange_rate_units_per_usd,rate_recorded_at,usd_equivalent_estimate,charged_amount,charged_currency,provider_fee,settled_amount,settlement_currency,donor_email\r\n");
    foreach (var row in result.Rows)
        csv.Append(string.Join(',', new[]
        {
            Cell(row.Date), Cell(row.Reference), Cell(row.ProviderTransactionId), Cell(row.Mode), Cell(row.Status), Cell(row.Campaign), Cell(row.Donor),
            Major(row.OriginalMinor), Cell(row.Currency), Cell(row.ExchangeRate), Cell(row.RateRecordedAt), Major(row.UsdEquivalentCents),
            Major(row.ChargedMinor), Cell(row.ChargedCurrency), Major(row.ProviderFeeMinor), Major(row.SettledMinor), Cell(row.SettlementCurrency), Cell(row.Email)
        })).Append("\r\n");
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"kindwell-payments-{DateTime.UtcNow:yyyyMMdd}.csv");
});

app.MapFallbackToFile("index.html");

app.Run();

async Task<SqliteConnection> OpenDatabase(CancellationToken cancellationToken = default)
{
    var connection = new SqliteConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
}

async Task InitializeDatabase()
{
    await using var db = await OpenDatabase();
    await using var command = db.CreateCommand();
    command.CommandText = """
        PRAGMA foreign_keys=ON;
        CREATE TABLE IF NOT EXISTS schema_migrations(migration_id TEXT PRIMARY KEY,applied_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS fundraisers(id INTEGER PRIMARY KEY AUTOINCREMENT,slug TEXT NOT NULL UNIQUE,title TEXT NOT NULL,summary TEXT NOT NULL,story TEXT NOT NULL,image_url TEXT NOT NULL,goal INTEGER NOT NULL,raised INTEGER NOT NULL DEFAULT 0,donation_count INTEGER NOT NULL DEFAULT 0,reported_raised INTEGER NOT NULL DEFAULT 0,reported_donation_count INTEGER NOT NULL DEFAULT 0,published INTEGER NOT NULL DEFAULT 0,featured INTEGER NOT NULL DEFAULT 0,created_at TEXT NOT NULL,category TEXT NOT NULL DEFAULT 'Community',organizer_name TEXT NOT NULL DEFAULT '',organizer_location TEXT NOT NULL DEFAULT '',organizer_profile_image TEXT NOT NULL DEFAULT '',organizer_bio TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS payment_demo_snapshots(fundraiser_id INTEGER PRIMARY KEY REFERENCES fundraisers(id) ON DELETE CASCADE,starting_amount INTEGER NOT NULL,goal INTEGER NOT NULL,started_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS users(id INTEGER PRIMARY KEY AUTOINCREMENT,email TEXT NOT NULL UNIQUE,name TEXT NOT NULL,password_hash TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS password_resets(id INTEGER PRIMARY KEY AUTOINCREMENT,user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,token_hash TEXT NOT NULL UNIQUE,expires_at TEXT NOT NULL,used INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS start_requests(id INTEGER PRIMARY KEY AUTOINCREMENT,category TEXT NOT NULL,beneficiary TEXT NOT NULL,reason TEXT NOT NULL,funds_plan TEXT NOT NULL DEFAULT '',updates_plan TEXT NOT NULL DEFAULT '',goal_usd INTEGER NOT NULL,timeline TEXT NOT NULL,name TEXT NOT NULL,email TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS fundraiser_applications(id INTEGER PRIMARY KEY AUTOINCREMENT,reference_code TEXT NOT NULL UNIQUE,resume_token_hash TEXT NOT NULL UNIQUE,status TEXT NOT NULL DEFAULT 'draft',current_step INTEGER NOT NULL DEFAULT 1,name TEXT,country TEXT,phone TEXT,email TEXT,title TEXT,category TEXT,beneficiary_name TEXT,beneficiary_country TEXT,target_amount_minor INTEGER,target_currency TEXT,short_description TEXT,story TEXT,persona_inquiry_id TEXT UNIQUE,persona_hosted_url TEXT,identity_status TEXT NOT NULL DEFAULT 'not_started',identity_redact_at TEXT,identity_redacted_at TEXT,request_more_info TEXT,rejection_reason TEXT,fundraiser_id INTEGER REFERENCES fundraisers(id),created_at TEXT NOT NULL,updated_at TEXT NOT NULL,submitted_at TEXT,published_at TEXT);
        CREATE TABLE IF NOT EXISTS withdrawal_requests(id INTEGER PRIMARY KEY AUTOINCREMENT,fundraiser_id INTEGER NOT NULL REFERENCES fundraisers(id),fundraiser_link TEXT NOT NULL,phone TEXT NOT NULL,social_platform TEXT NOT NULL,social_handle TEXT NOT NULL,payment_method TEXT NOT NULL DEFAULT '',payment_details TEXT NOT NULL DEFAULT '',status TEXT NOT NULL DEFAULT 'pending',created_at TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_fundraiser_applications_status_date ON fundraiser_applications(status,created_at DESC);
        CREATE TABLE IF NOT EXISTS fundraiser_application_files(id INTEGER PRIMARY KEY AUTOINCREMENT,application_id INTEGER NOT NULL REFERENCES fundraiser_applications(id) ON DELETE CASCADE,kind TEXT NOT NULL,stored_name TEXT NOT NULL UNIQUE,original_name TEXT NOT NULL,content_type TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_application_files_application ON fundraiser_application_files(application_id,id);
        CREATE TABLE IF NOT EXISTS fundraiser_audit_log(id INTEGER PRIMARY KEY AUTOINCREMENT,application_id INTEGER REFERENCES fundraiser_applications(id),entity_type TEXT NOT NULL,entity_id INTEGER NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,details TEXT NOT NULL DEFAULT '',created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS persona_webhook_events(event_id TEXT PRIMARY KEY,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS fundraiser_photos(id INTEGER PRIMARY KEY AUTOINCREMENT,fundraiser_id INTEGER NOT NULL REFERENCES fundraisers(id) ON DELETE CASCADE,image_url TEXT NOT NULL,alt_text TEXT NOT NULL DEFAULT '',sort_order INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS donations(id INTEGER PRIMARY KEY AUTOINCREMENT,fundraiser_id INTEGER NOT NULL REFERENCES fundraisers(id) ON DELETE CASCADE,amount INTEGER NOT NULL,donor_name TEXT NOT NULL,is_anonymous INTEGER NOT NULL DEFAULT 0,status TEXT NOT NULL,provider_session_id TEXT UNIQUE,created_at TEXT NOT NULL,paid_at TEXT);
        CREATE TABLE IF NOT EXISTS exchange_rate_snapshots(id INTEGER PRIMARY KEY AUTOINCREMENT,source TEXT NOT NULL,fetched_at TEXT NOT NULL,provider_updated_at TEXT,rates_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS campaign_updates(id INTEGER PRIMARY KEY AUTOINCREMENT,fundraiser_id INTEGER NOT NULL REFERENCES fundraisers(id) ON DELETE CASCADE,title TEXT NOT NULL,body TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_campaign_updates_fundraiser_date ON campaign_updates(fundraiser_id,created_at DESC);
        CREATE TABLE IF NOT EXISTS fundraiser_comments(id INTEGER PRIMARY KEY AUTOINCREMENT,fundraiser_id INTEGER NOT NULL REFERENCES fundraisers(id) ON DELETE CASCADE,email TEXT NOT NULL,name TEXT NOT NULL DEFAULT 'Kindwell visitor',body TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_fundraiser_comments_fundraiser_id ON fundraiser_comments(fundraiser_id,id DESC);
        CREATE TABLE IF NOT EXISTS contact_messages(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL,email TEXT NOT NULL DEFAULT '',subject TEXT NOT NULL DEFAULT '',message TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ledger_transactions(id INTEGER PRIMARY KEY AUTOINCREMENT,donation_id INTEGER NOT NULL UNIQUE REFERENCES donations(id) ON DELETE RESTRICT,currency TEXT NOT NULL CHECK(currency='usd'),amount INTEGER NOT NULL CHECK(amount>0),occurred_at TEXT NOT NULL,provider_reference TEXT,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ledger_postings(id INTEGER PRIMARY KEY AUTOINCREMENT,transaction_id INTEGER NOT NULL REFERENCES ledger_transactions(id) ON DELETE RESTRICT,account_code TEXT NOT NULL CHECK(account_code IN ('processor_clearing','campaign_funds_payable')),side TEXT NOT NULL CHECK(side IN ('debit','credit')),amount INTEGER NOT NULL CHECK(amount>0),UNIQUE(transaction_id,account_code,side));
        CREATE INDEX IF NOT EXISTS idx_ledger_transactions_occurred_at ON ledger_transactions(occurred_at DESC);
        CREATE TRIGGER IF NOT EXISTS trg_ledger_transactions_no_update
        BEFORE UPDATE ON ledger_transactions BEGIN SELECT RAISE(ABORT,'Ledger transactions are immutable'); END;
        CREATE TRIGGER IF NOT EXISTS trg_ledger_transactions_no_delete
        BEFORE DELETE ON ledger_transactions BEGIN SELECT RAISE(ABORT,'Ledger transactions are immutable'); END;
        CREATE TRIGGER IF NOT EXISTS trg_ledger_postings_no_update
        BEFORE UPDATE ON ledger_postings BEGIN SELECT RAISE(ABORT,'Ledger postings are immutable'); END;
        CREATE TRIGGER IF NOT EXISTS trg_ledger_postings_no_delete
        BEFORE DELETE ON ledger_postings BEGIN SELECT RAISE(ABORT,'Ledger postings are immutable'); END;
        """;
    await command.ExecuteNonQueryAsync();
    await command.DisposeAsync();
    var applicationColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var columnQuery = db.CreateCommand())
    {
        columnQuery.CommandText = "PRAGMA table_info(fundraiser_applications)";
        await using var columnReader = await columnQuery.ExecuteReaderAsync();
        while (await columnReader.ReadAsync()) applicationColumns.Add(columnReader.GetString(1));
    }
    if (!applicationColumns.Contains("persona_hosted_url"))
    {
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = "ALTER TABLE fundraiser_applications ADD COLUMN persona_hosted_url TEXT";
        await addColumn.ExecuteNonQueryAsync();
    }
    var applicationColumnDefinitions = new Dictionary<string, string>
    {
        ["address"] = "TEXT",
        ["beneficiary_relationship"] = "TEXT",
        ["identity_number"] = "TEXT",
        ["identity_method"] = "TEXT",
        ["goal_email_sent_at"] = "TEXT"
    };
    foreach (var (column, definition) in applicationColumnDefinitions)
    {
        if (applicationColumns.Contains(column)) continue;
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = $"ALTER TABLE fundraiser_applications ADD COLUMN {column} {definition}";
        await addColumn.ExecuteNonQueryAsync();
    }
    var commentColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var columnQuery = db.CreateCommand())
    {
        columnQuery.CommandText = "PRAGMA table_info(fundraiser_comments)";
        await using var columnReader = await columnQuery.ExecuteReaderAsync();
        while (await columnReader.ReadAsync()) commentColumns.Add(columnReader.GetString(1));
    }
    if (!commentColumns.Contains("name"))
    {
        await using var addName = db.CreateCommand();
        addName.CommandText = "ALTER TABLE fundraiser_comments ADD COLUMN name TEXT NOT NULL DEFAULT 'Kindwell visitor'";
        await addName.ExecuteNonQueryAsync();
    }
    var columnsByTable = new Dictionary<string, (string column, string definition)[]>
    {
        ["fundraiser_comments"] = [("hidden", "INTEGER NOT NULL DEFAULT 0"), ("admin_reply", "TEXT NOT NULL DEFAULT ''"), ("moderation_status", "TEXT NOT NULL DEFAULT 'visible'")],
        ["contact_messages"] = [("phone", "TEXT NOT NULL DEFAULT ''"), ("reference_code", "TEXT"), ("status", "TEXT NOT NULL DEFAULT 'unread'"), ("archived", "INTEGER NOT NULL DEFAULT 0"), ("admin_reply", "TEXT NOT NULL DEFAULT ''"), ("replied_at", "TEXT")],
        ["fundraisers"] = [("archived_at", "TEXT"), ("deleted_at", "TEXT")]
    };
    foreach (var (table, definitions) in columnsByTable)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var columnQuery = db.CreateCommand())
        {
            columnQuery.CommandText = $"PRAGMA table_info({table})";
            await using var columnReader = await columnQuery.ExecuteReaderAsync();
            while (await columnReader.ReadAsync()) existingColumns.Add(columnReader.GetString(1));
        }
        foreach (var (column, definition) in definitions)
        {
            if (existingColumns.Contains(column)) continue;
            await using var addColumn = db.CreateCommand();
            addColumn.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
            await addColumn.ExecuteNonQueryAsync();
        }
    }
    var startRequestColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var columnQuery = db.CreateCommand())
    {
        columnQuery.CommandText = "PRAGMA table_info(start_requests)";
        await using var columnReader = await columnQuery.ExecuteReaderAsync();
        while (await columnReader.ReadAsync()) startRequestColumns.Add(columnReader.GetString(1));
    }
    foreach (var (column, definition) in new[] { ("funds_plan", "TEXT NOT NULL DEFAULT ''"), ("updates_plan", "TEXT NOT NULL DEFAULT ''") })
    {
        if (startRequestColumns.Contains(column)) continue;
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = $"ALTER TABLE start_requests ADD COLUMN {column} {definition}";
        await addColumn.ExecuteNonQueryAsync();
    }
    var donationColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var columnQuery = db.CreateCommand())
    {
        columnQuery.CommandText = "PRAGMA table_info(donations)";
        await using var columnReader = await columnQuery.ExecuteReaderAsync();
        while (await columnReader.ReadAsync()) donationColumns.Add(columnReader.GetString(1));
    }
    foreach (var (column, definition) in new[]
    {
        ("provider", "TEXT NOT NULL DEFAULT 'paymentwings'"), ("provider_transaction_id", "TEXT"),
        ("currency", "TEXT NOT NULL DEFAULT 'USD'"), ("original_amount_minor", "INTEGER"), ("exchange_rate", "TEXT"),
        ("rate_fetched_at", "TEXT"), ("rate_source", "TEXT"), ("provider_mode", "TEXT"),
        ("charged_amount_minor", "INTEGER"), ("charged_currency", "TEXT"), ("provider_fee_minor", "INTEGER"),
        ("settled_amount_minor", "INTEGER"), ("settlement_currency", "TEXT"), ("donor_email", "TEXT"), ("provider_secret", "TEXT")
    })
    {
        if (donationColumns.Contains(column)) continue;
        await using var addProviderColumn = db.CreateCommand();
        addProviderColumn.CommandText = $"ALTER TABLE donations ADD COLUMN {column} {definition}";
        await addProviderColumn.ExecuteNonQueryAsync();
    }
    if (!donationColumns.Contains("paid_at"))
    {
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = "ALTER TABLE donations ADD COLUMN paid_at TEXT";
        await addColumn.ExecuteNonQueryAsync();
    }
    await using (var ledgerMigration = await db.BeginTransactionAsync())
    {
        await using var migrateLedger = db.CreateCommand();
        migrateLedger.Transaction = (SqliteTransaction)ledgerMigration;
        migrateLedger.CommandText = """
            INSERT OR IGNORE INTO ledger_transactions(donation_id,currency,amount,occurred_at,provider_reference,created_at)
            SELECT id,'usd',amount,COALESCE(paid_at,created_at),provider_session_id,COALESCE(paid_at,created_at)
            FROM donations WHERE status='succeeded';
            INSERT OR IGNORE INTO ledger_postings(transaction_id,account_code,side,amount)
            SELECT id,'processor_clearing','debit',amount FROM ledger_transactions;
            INSERT OR IGNORE INTO ledger_postings(transaction_id,account_code,side,amount)
            SELECT id,'campaign_funds_payable','credit',amount FROM ledger_transactions;
            """;
        await migrateLedger.ExecuteNonQueryAsync();
        await ledgerMigration.CommitAsync();
    }
    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var columnQuery = db.CreateCommand())
    {
        columnQuery.CommandText = "PRAGMA table_info(fundraisers)";
        await using var columnReader = await columnQuery.ExecuteReaderAsync();
        while (await columnReader.ReadAsync()) columns.Add(columnReader.GetString(1));
    }
    var needsOpeningBalanceMigration = !columns.Contains("reported_raised") || !columns.Contains("reported_donation_count");
    if (!columns.Contains("reported_raised"))
    {
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = "ALTER TABLE fundraisers ADD COLUMN reported_raised INTEGER NOT NULL DEFAULT 0";
        await addColumn.ExecuteNonQueryAsync();
    }
    if (!columns.Contains("reported_donation_count"))
    {
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = "ALTER TABLE fundraisers ADD COLUMN reported_donation_count INTEGER NOT NULL DEFAULT 0";
        await addColumn.ExecuteNonQueryAsync();
    }
    if (!columns.Contains("category"))
    {
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = "ALTER TABLE fundraisers ADD COLUMN category TEXT NOT NULL DEFAULT 'Community'";
        await addColumn.ExecuteNonQueryAsync();
    }
    foreach (var (column, definition) in new[]
    {
        ("organizer_name", "TEXT NOT NULL DEFAULT ''"),
        ("organizer_location", "TEXT NOT NULL DEFAULT ''"),
        ("organizer_profile_image", "TEXT NOT NULL DEFAULT ''"),
        ("organizer_bio", "TEXT NOT NULL DEFAULT ''")
    })
    {
        if (columns.Contains(column)) continue;
        await using var addColumn = db.CreateCommand();
        addColumn.CommandText = $"ALTER TABLE fundraisers ADD COLUMN {column} {definition}";
        await addColumn.ExecuteNonQueryAsync();
    }
    await using (var categoryMigration = await db.BeginTransactionAsync())
    {
        await using var migrationCheck = db.CreateCommand();
        migrationCheck.Transaction = (SqliteTransaction)categoryMigration;
        migrationCheck.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE migration_id='legacy-campaign-categories-v1'";
        if (Convert.ToInt64(await migrationCheck.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0)
        {
            await using var backfillCategories = db.CreateCommand();
            backfillCategories.Transaction = (SqliteTransaction)categoryMigration;
            backfillCategories.CommandText = """
                UPDATE fundraisers
                SET category=CASE slug
                    WHEN 'a-brighter-start-for-maya' THEN 'Emergency'
                    WHEN 'keeping-the-neighborhood-garden-growing' THEN 'Environment'
                    WHEN 'a-safe-ride-to-every-appointment' THEN 'Medical'
                END
                WHERE category='Community'
                  AND slug IN ('a-brighter-start-for-maya','keeping-the-neighborhood-garden-growing','a-safe-ride-to-every-appointment')
                """;
            await backfillCategories.ExecuteNonQueryAsync();
            await using var recordMigration = db.CreateCommand();
            recordMigration.Transaction = (SqliteTransaction)categoryMigration;
            recordMigration.CommandText = "INSERT INTO schema_migrations(migration_id,applied_at) VALUES('legacy-campaign-categories-v1',$date)";
            recordMigration.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
            await recordMigration.ExecuteNonQueryAsync();
        }
        await categoryMigration.CommitAsync();
    }
    await using (var renameCategories = db.CreateCommand())
    {
        renameCategories.CommandText = "UPDATE fundraisers SET category=CASE category WHEN 'Emergency' THEN 'Emergencies' ELSE 'Funerals & Memorials' END WHERE category IN ('Emergency','Memorial')";
        await renameCategories.ExecuteNonQueryAsync();
    }
    await using (var starterBalanceMigration = await db.BeginTransactionAsync())
    {
        await using var migrationCheck = db.CreateCommand();
        migrationCheck.Transaction = (SqliteTransaction)starterBalanceMigration;
        migrationCheck.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE migration_id='remove-demo-campaign-balances-v1'";
        if (Convert.ToInt64(await migrationCheck.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0)
        {
            await using var clearStarterBalances = db.CreateCommand();
            clearStarterBalances.Transaction = (SqliteTransaction)starterBalanceMigration;
            clearStarterBalances.CommandText = """
                UPDATE fundraisers SET reported_raised=0,reported_donation_count=0
                WHERE slug IN ('a-brighter-start-for-maya','keeping-the-neighborhood-garden-growing','a-safe-ride-to-every-appointment')
                  AND raised=0 AND donation_count=0
                  AND reported_raised IN (1264000,613500,1748200)
                """;
            await clearStarterBalances.ExecuteNonQueryAsync();
            await using var recordMigration = db.CreateCommand();
            recordMigration.Transaction = (SqliteTransaction)starterBalanceMigration;
            recordMigration.CommandText = "INSERT INTO schema_migrations(migration_id,applied_at) VALUES('remove-demo-campaign-balances-v1',$date)";
            recordMigration.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
            await recordMigration.ExecuteNonQueryAsync();
        }
        await starterBalanceMigration.CommitAsync();
    }
    if (needsOpeningBalanceMigration)
    {
        await using var migrate = db.CreateCommand();
        migrate.CommandText = "UPDATE fundraisers SET reported_raised=MAX(0,raised-COALESCE((SELECT SUM(amount) FROM donations WHERE fundraiser_id=fundraisers.id AND status='succeeded'),0)),raised=COALESCE((SELECT SUM(amount) FROM donations WHERE fundraiser_id=fundraisers.id AND status='succeeded'),0),reported_donation_count=MAX(0,donation_count-COALESCE((SELECT COUNT(*) FROM donations WHERE fundraiser_id=fundraisers.id AND status='succeeded'),0)),donation_count=COALESCE((SELECT COUNT(*) FROM donations WHERE fundraiser_id=fundraisers.id AND status='succeeded'),0)";
        await migrate.ExecuteNonQueryAsync();
    }
    await using var count = db.CreateCommand();
    count.CommandText = "SELECT COUNT(*) FROM fundraisers";
    if (Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture) != 0) return;
    var seeds = new[]
    {
        new SeedCampaign("A brighter start for Maya", "Help a young family rebuild after a house fire", "After a late-night electrical fire displaced Maya and her two children, their neighbors began collecting what they could. Contributions will help replace everyday essentials, cover temporary housing, and give this family room to begin again.", "https://images.unsplash.com/photo-1488521787991-ed7bbaae773c?auto=format&fit=crop&w=1000&q=82", 1800000, "Emergency"),
        new SeedCampaign("Keeping the neighborhood garden growing", "A little patch of green with room for everyone", "For eight years, the Maple Street garden has brought neighbors together. This season we are raising funds for accessible paths, new soil, and a water-saving irrigation system so the garden can welcome even more families.", "https://images.unsplash.com/photo-1416879595882-3373a0480b5b?auto=format&fit=crop&w=1000&q=82", 950000, "Environment"),
        new SeedCampaign("A safe ride to every appointment", "Reliable transport makes recovery possible", "Getting to regular treatment should not be another worry. This community fund will help cover accessible rides for local residents attending ongoing medical appointments, with funds distributed through the care team.", "https://images.unsplash.com/photo-1576091160399-112ba8d25d1d?auto=format&fit=crop&w=1000&q=82", 2400000, "Medical")
    };
    var organizerProfiles = new Dictionary<string, (string location, string image, string bio)>
    {
        ["A brighter start for Maya"] = ("Lagos, Nigeria", "https://images.unsplash.com/photo-1544005313-94ddf0286df2?auto=format&fit=crop&w=500&q=80", "Helping my family rebuild after a sudden fire with practical support and a safe place to restart."),
        ["Keeping the neighborhood garden growing"] = ("Austin, Texas", "https://images.unsplash.com/photo-1500648767791-00dcc994a43e?auto=format&fit=crop&w=500&q=80", "Community gardener supporting neighbors through shared green spaces and easy access to fresh food."),
        ["A safe ride to every appointment"] = ("Accra, Ghana", "https://images.unsplash.com/photo-1494790108377-be9c29b29330?auto=format&fit=crop&w=500&q=80", "I organize transport support so patients can keep showing up for care, work, and family time.")
    };
    foreach (var seed in seeds)
    {
        var organizer = organizerProfiles[seed.Title];
        await using var insert = db.CreateCommand();
        insert.CommandText = "INSERT INTO fundraisers(slug,title,summary,story,image_url,goal,reported_raised,reported_donation_count,published,featured,created_at,category,organizer_name,organizer_location,organizer_profile_image,organizer_bio) VALUES($slug,$title,$summary,$story,$image,$goal,0,0,1,1,$created,$category,$organizer_name,$organizer_location,$organizer_profile_image,$organizer_bio)";
        insert.Parameters.AddWithValue("$slug", Slugify(seed.Title));
        insert.Parameters.AddWithValue("$title", seed.Title);
        insert.Parameters.AddWithValue("$summary", seed.Summary);
        insert.Parameters.AddWithValue("$story", seed.Story);
        insert.Parameters.AddWithValue("$image", seed.Image);
        insert.Parameters.AddWithValue("$goal", seed.Goal);
        insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        insert.Parameters.AddWithValue("$category", seed.Category);
        insert.Parameters.AddWithValue("$organizer_name", seed.Title.Contains("Maya") ? "Maya Sanni" : seed.Title.Contains("garden") ? "Aisha Brown" : "Nadia Mensah");
        insert.Parameters.AddWithValue("$organizer_location", organizer.location);
        insert.Parameters.AddWithValue("$organizer_profile_image", organizer.image);
        insert.Parameters.AddWithValue("$organizer_bio", organizer.bio);
        await insert.ExecuteNonQueryAsync();
    }
}

async Task EnsureCommunityFundraiser()
{
    await using var db = await OpenDatabase();
    await using var insert = db.CreateCommand();
    insert.CommandText = "INSERT OR IGNORE INTO fundraisers(slug,title,summary,story,image_url,goal,published,featured,created_at,category,organizer_name,organizer_location) VALUES('kindwell-community-groups','Kindwell Community Groups','Support our food, water, clothing and homeless outreach across the USA','Kindwell Community Groups travels around the United States providing fresh food, clean water, clothing and support for people experiencing homelessness. Your gift covers monthly expenses like transportation, supplies, storage and events, so more of every effort reaches people in need.','/community-1.jpg',1000000,1,0,$created,'Kindwell Community Groups','Kindwell Community Groups','United States')";
    insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
    await insert.ExecuteNonQueryAsync();
}

string CurrentMode()
{
    var key = Environment.GetEnvironmentVariable("ONEPAY_API_KEY");
    return string.IsNullOrWhiteSpace(key) || key.Contains("test", StringComparison.OrdinalIgnoreCase) ? "test" : "live";
}

ModeScope ResolveMode(string? mode) => mode?.ToLowerInvariant() switch
{
    null or "" => new ModeScope(CurrentMode(), false),
    "all" => new ModeScope(null, false),
    "test" => new ModeScope("test", false),
    "live" => new ModeScope("live", false),
    _ => new ModeScope(null, true)
};

PaymentFilter ParsePaymentFilter(string? q, string? status, string? currency, string? mode, string? from, string? to)
{
    var scope = ResolveMode(mode);
    if (scope.Invalid) return new PaymentFilter(null, null, null, null, null, null, "Mode must be test, live or all.");
    if (status is not null && status is not ("pending" or "succeeded" or "failed" or "refunded")) return new PaymentFilter(null, null, null, null, null, null, "Choose a valid payment status.");
    if (currency is not null && !System.Text.RegularExpressions.Regex.IsMatch(currency, "^[A-Za-z]{3}$")) return new PaymentFilter(null, null, null, null, null, null, "Currency must be a 3-letter code.");
    if (from is not null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return new PaymentFilter(null, null, null, null, null, null, "Start date must use YYYY-MM-DD format.");
    if (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return new PaymentFilter(null, null, null, null, null, null, "End date must use YYYY-MM-DD format.");
    var search = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
    if (search is { Length: > 100 }) return new PaymentFilter(null, null, null, null, null, null, "Search text is too long.");
    return new PaymentFilter(search, status, currency?.ToUpperInvariant(), scope.Filter, from, to, null);
}

async Task<(List<PaymentRow> Rows, int Total)> QueryPayments(PaymentFilter filter, int limit, int offset, CancellationToken cancellationToken)
{
    const string where = """
        WHERE ($mode IS NULL OR d.provider_mode=$mode)
          AND ($status IS NULL OR d.status=$status)
          AND ($currency IS NULL OR d.currency=$currency)
          AND ($from IS NULL OR date(COALESCE(d.paid_at,d.created_at))>=$from)
          AND ($to IS NULL OR date(COALESCE(d.paid_at,d.created_at))<=$to)
          AND ($q IS NULL OR instr(lower(COALESCE(d.provider_session_id,'')||' '||COALESCE(d.provider_transaction_id,'')||' '||f.title||' '||CASE WHEN d.is_anonymous=1 THEN 'anonymous' ELSE d.donor_name END||' '||d.currency||' '||COALESCE(d.donor_email,'')),lower($q))>0)
        """;
    void Bind(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$mode", (object?)filter.Mode ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (object?)filter.Status ?? DBNull.Value);
        command.Parameters.AddWithValue("$currency", (object?)filter.Currency ?? DBNull.Value);
        command.Parameters.AddWithValue("$from", (object?)filter.From ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)filter.To ?? DBNull.Value);
        command.Parameters.AddWithValue("$q", (object?)filter.Search ?? DBNull.Value);
    }
    await using var db = await OpenDatabase(cancellationToken);
    await using var count = db.CreateCommand();
    count.CommandText = $"SELECT COUNT(*) FROM donations d JOIN fundraisers f ON f.id=d.fundraiser_id {where}";
    Bind(count);
    var total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    await using var command = db.CreateCommand();
    command.CommandText = $"""
        SELECT d.id,f.title,d.donor_name,d.is_anonymous,d.status,d.currency,COALESCE(d.original_amount_minor,d.amount),d.exchange_rate,d.rate_fetched_at,
               d.amount,d.charged_amount_minor,d.charged_currency,d.provider_fee_minor,d.settled_amount_minor,d.settlement_currency,
               d.provider_session_id,d.provider_transaction_id,               d.provider_mode,COALESCE(d.paid_at,d.created_at),d.donor_email
        FROM donations d JOIN fundraisers f ON f.id=d.fundraiser_id {where}
        ORDER BY COALESCE(d.paid_at,d.created_at) DESC,d.id DESC LIMIT $limit OFFSET $offset
        """;
    Bind(command);
    command.Parameters.AddWithValue("$limit", limit);
    command.Parameters.AddWithValue("$offset", offset);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var rows = new List<PaymentRow>();
    string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    long? Long(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
    while (await reader.ReadAsync(cancellationToken))
        rows.Add(new PaymentRow(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(3) == 1 ? "Anonymous" : reader.GetString(2), reader.GetString(4), reader.GetString(5), reader.GetInt64(6), Text(7), Text(8),
            reader.GetInt64(9), Long(10), Text(11), Long(12), Long(13), Text(14), Text(15), Text(16), Text(17), reader.GetString(18), Text(19)));
    return (rows, total);
}

bool IsValidEmail(string value)
{
    if (value.Length is 0 or > 254) return false;
    try { return new System.Net.Mail.MailAddress(value).Address == value; }
    catch (FormatException) { return false; }
}

// Returns "succeeded", "failed", "pending" or "unverified" (could not be checked with the provider).
async Task<string> ConfirmDonationPayment(string txRef, CancellationToken cancellationToken)
{
    string? goalEmailAddress = null;
    string? goalEmailName = null;
    string? goalEmailTitle = null;
    string? goalEmailSlug = null;
    var goalReached = false;
    await using var db = await OpenDatabase(cancellationToken);
    await using var getDonation = db.CreateCommand();
    getDonation.CommandText = "SELECT id,fundraiser_id,amount,status,currency,COALESCE(original_amount_minor,amount),provider_transaction_id,provider,provider_mode FROM donations WHERE provider_session_id=$tx_ref";
    getDonation.Parameters.AddWithValue("$tx_ref", txRef);
    long donationId, fundraiserId, amount, originalMinor;
    string status, donationCurrency, provider, providerMode;
    string? providerTransactionId;
    await using (var donationReader = await getDonation.ExecuteReaderAsync(cancellationToken))
    {
        if (!await donationReader.ReadAsync(cancellationToken)) return "unknown";
        donationId = donationReader.GetInt64(0);
        fundraiserId = donationReader.GetInt64(1);
        amount = donationReader.GetInt64(2);
        status = donationReader.GetString(3);
        donationCurrency = donationReader.GetString(4);
        originalMinor = donationReader.GetInt64(5);
        providerTransactionId = donationReader.IsDBNull(6) ? null : donationReader.GetString(6);
        provider = donationReader.GetString(7);
        providerMode = donationReader.IsDBNull(8) ? "" : donationReader.GetString(8);
    }
    if (status is "succeeded" or "failed") return status;
    if (string.IsNullOrWhiteSpace(providerTransactionId)) return "pending";

    string verifiedStatus, verifiedCurrency;
    decimal verifiedAmount;
    string verifiedRef;
    long? chargedMinor, feeMinor, settledMinor;
    string? settlementCurrency;
    if (provider == "onepay")
    {
        var apiKey = Environment.GetEnvironmentVariable("ONEPAY_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey)) return "unverified";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/payments/{Uri.EscapeDataString(providerTransactionId)}");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
            using var response = await onePayHttp.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return response.StatusCode == System.Net.HttpStatusCode.NotFound ? "pending" : "unverified";
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var data = result.RootElement;
            string? Text(string name) => data.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
            verifiedStatus = Text("status") ?? "";
            verifiedRef = Text("id") ?? "";
            var orderRef = Text("reference");
            var livemode = data.TryGetProperty("livemode", out var liveValue) && liveValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? liveValue.GetBoolean() : (bool?)null;
            if (orderRef != txRef || livemode != (providerMode == "live") || providerMode is not ("live" or "test")) return "unverified";
            verifiedCurrency = Text("currency") ?? "";
            verifiedAmount = decimal.TryParse(Text("baseAmount") ?? Text("amount"), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount) ? parsedAmount : -1;
            chargedMinor = null;
            feeMinor = null;
            settledMinor = null;
            settlementCurrency = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            app.Logger.LogWarning(ex, "Could not verify 1pay.cx transaction {TxRef}.", txRef);
            return "unverified";
        }
    }
    else if (provider == "paylio")
    {
        var apiKey = Environment.GetEnvironmentVariable("PAYLIO_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey)) return "unverified";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"payment-status?payment_id={Uri.EscapeDataString(providerTransactionId)}");
            request.Headers.Add("X-API-Key", apiKey);
            using var response = await paylioHttp.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return response.StatusCode == System.Net.HttpStatusCode.NotFound ? "pending" : "unverified";
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var data = result.RootElement;
            string? Text(string name) => data.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
            decimal? Money(string name) => decimal.TryParse(Text(name), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            verifiedStatus = (Text("forward_status") ?? "").ToLowerInvariant() switch
            {
                "completed" => "successful",
                "failed" or "canceled" or "cancelled" => "failed",
                _ => "pending"
            };
            verifiedRef = providerTransactionId;
            verifiedCurrency = Text("currency") ?? "";
            verifiedAmount = Money("original_amount") ?? Money("amount") ?? -1;
            chargedMinor = Money("amount") is { } charged ? DonationMoney.ToMinor(charged) : null;
            feeMinor = null;
            settledMinor = Money("forwarded_amount") is { } forwarded ? DonationMoney.ToMinor(forwarded) : null;
            settlementCurrency = settledMinor is null ? null : "USDC";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            app.Logger.LogWarning(ex, "Could not verify Paylio payment for {TxRef}.", txRef);
            return "unverified";
        }
    }
    else if (provider == "paymentwings")
    {
        try
        {
            // The lookup endpoint is public; it is only used to learn the status. The signed webhook is the source of truth for fulfilment.
            using var response = await paymentwingsHttp.GetAsync($"api/lookup/{Uri.EscapeDataString(providerTransactionId)}", cancellationToken);
            if (!response.IsSuccessStatusCode) return response.StatusCode == System.Net.HttpStatusCode.NotFound ? "pending" : "unverified";
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!result.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return "pending";
            verifiedStatus = data.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            verifiedRef = data.TryGetProperty("tid", out var r) ? r.GetString() ?? "" : "";
            verifiedCurrency = data.TryGetProperty("currency", out var c) ? c.GetString() ?? "" : "";
            verifiedAmount = data.TryGetProperty("amount", out var a) && decimal.TryParse(a.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
            chargedMinor = null;
            feeMinor = null;
            settledMinor = null;
            settlementCurrency = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { app.Logger.LogWarning(ex, "Could not verify Paymentwings transaction {TxRef}.", txRef); return "unverified"; }
    }
    else return "unverified";

    if (verifiedRef != providerTransactionId) return "unverified";
    if (verifiedStatus.Equals("failed", StringComparison.OrdinalIgnoreCase) || verifiedStatus.Equals("cancelled", StringComparison.OrdinalIgnoreCase) || verifiedStatus.Equals("canceled", StringComparison.OrdinalIgnoreCase) || verifiedStatus.Equals("expired", StringComparison.OrdinalIgnoreCase))
    {
        await using var markFailed = db.CreateCommand();
        markFailed.CommandText = "UPDATE donations SET status='failed' WHERE id=$id AND status='pending'";
        markFailed.Parameters.AddWithValue("$id", donationId);
        await markFailed.ExecuteNonQueryAsync(cancellationToken);
        return "failed";
    }
    if (!verifiedStatus.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase)
        && !verifiedStatus.Equals("successful", StringComparison.OrdinalIgnoreCase)
        && !verifiedStatus.Equals("paid", StringComparison.OrdinalIgnoreCase)) return "pending";
    if (!verifiedCurrency.Equals(donationCurrency, StringComparison.OrdinalIgnoreCase) || DonationMoney.ToMinor(verifiedAmount) != originalMinor)
    {
        app.Logger.LogWarning("{Provider} transaction {TxRef} did not match the expected amount or currency; not recorded.", provider, txRef);
        return "unverified";
    }

    await using var transaction = await db.BeginTransactionAsync(cancellationToken);
    var paidAt = DateTimeOffset.UtcNow.ToString("O");
    await using var confirm = db.CreateCommand();
    confirm.Transaction = (SqliteTransaction)transaction;
    confirm.CommandText = """
        UPDATE donations SET status='succeeded',paid_at=$paid_at,provider_transaction_id=$provider_id,
            charged_amount_minor=$charged,charged_currency=$charged_currency,provider_fee_minor=$fee,
            settled_amount_minor=$settled,settlement_currency=$settlement_currency
        WHERE id=$id AND status='pending'
        """;
    confirm.Parameters.AddWithValue("$id", donationId);
    confirm.Parameters.AddWithValue("$paid_at", paidAt);
    confirm.Parameters.AddWithValue("$provider_id", (object?)providerTransactionId ?? DBNull.Value);
    confirm.Parameters.AddWithValue("$charged", (object?)chargedMinor ?? DBNull.Value);
    confirm.Parameters.AddWithValue("$charged_currency", verifiedCurrency.ToUpperInvariant());
    confirm.Parameters.AddWithValue("$fee", (object?)feeMinor ?? DBNull.Value);
    confirm.Parameters.AddWithValue("$settled", (object?)settledMinor ?? DBNull.Value);
    confirm.Parameters.AddWithValue("$settlement_currency", (object?)settlementCurrency ?? DBNull.Value);
    if (await confirm.ExecuteNonQueryAsync(cancellationToken) == 1)
    {
        await using var ledger = db.CreateCommand();
        ledger.Transaction = (SqliteTransaction)transaction;
        ledger.CommandText = """
            INSERT INTO ledger_transactions(donation_id,currency,amount,occurred_at,provider_reference,created_at)
            VALUES($donation_id,'usd',$amount,$occurred_at,$provider_reference,$created_at);
            SELECT last_insert_rowid();
            """;
        ledger.Parameters.AddWithValue("$donation_id", donationId);
        ledger.Parameters.AddWithValue("$amount", amount);
        ledger.Parameters.AddWithValue("$occurred_at", paidAt);
        ledger.Parameters.AddWithValue("$provider_reference", txRef);
        ledger.Parameters.AddWithValue("$created_at", paidAt);
        var ledgerId = Convert.ToInt64(await ledger.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        await using var postings = db.CreateCommand();
        postings.Transaction = (SqliteTransaction)transaction;
        postings.CommandText = """
            INSERT INTO ledger_postings(transaction_id,account_code,side,amount)
            VALUES
                ($transaction_id,'processor_clearing','debit',$amount),
                ($transaction_id,'campaign_funds_payable','credit',$amount)
            """;
        postings.Parameters.AddWithValue("$transaction_id", ledgerId);
        postings.Parameters.AddWithValue("$amount", amount);
        await postings.ExecuteNonQueryAsync(cancellationToken);
        await using var updateFundraiser = db.CreateCommand();
        updateFundraiser.Transaction = (SqliteTransaction)transaction;
        updateFundraiser.CommandText = """
            UPDATE fundraisers
            SET raised=raised+$amount,
                donation_count=donation_count+1,
                published=CASE WHEN raised+$amount+reported_raised>=goal THEN 0 ELSE published END,
                archived_at=CASE WHEN raised+$amount+reported_raised>=goal THEN COALESCE(archived_at,$paid_at) ELSE archived_at END
            WHERE id=$fundraiser
            """;
        updateFundraiser.Parameters.AddWithValue("$amount", amount);
        updateFundraiser.Parameters.AddWithValue("$paid_at", paidAt);
        updateFundraiser.Parameters.AddWithValue("$fundraiser", fundraiserId);
        await updateFundraiser.ExecuteNonQueryAsync(cancellationToken);
        await using var goalQuery = db.CreateCommand();
        goalQuery.Transaction = (SqliteTransaction)transaction;
        goalQuery.CommandText = """
            SELECT f.slug,f.title,f.goal,f.raised+f.reported_raised,a.email,a.name,a.goal_email_sent_at
            FROM fundraisers f
            LEFT JOIN fundraiser_applications a ON a.fundraiser_id=f.id
            WHERE f.id=$fundraiser
            """;
        goalQuery.Parameters.AddWithValue("$fundraiser", fundraiserId);
        await using var goalReader = await goalQuery.ExecuteReaderAsync(cancellationToken);
        if (await goalReader.ReadAsync(cancellationToken) && goalReader.GetInt64(2) <= goalReader.GetInt64(3)
            && !goalReader.IsDBNull(4) && !goalReader.IsDBNull(5))
        {
            goalReached = goalReader.IsDBNull(6);
            goalEmailSlug = goalReader.GetString(0);
            goalEmailTitle = goalReader.GetString(1);
            goalEmailAddress = goalReader.GetString(4);
            goalEmailName = goalReader.GetString(5);
        }
    }
    await transaction.CommitAsync(cancellationToken);
    if (goalReached && !string.IsNullOrWhiteSpace(goalEmailAddress) && !string.IsNullOrWhiteSpace(goalEmailName)
        && !string.IsNullOrWhiteSpace(goalEmailTitle) && !string.IsNullOrWhiteSpace(goalEmailSlug))
    {
        var publicBase = app.Configuration["PUBLIC_BASE_URL"]?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(publicBase)) publicBase = "https://kindwell.care";
        var link = $"{publicBase}/fundraisers/{Uri.EscapeDataString(goalEmailSlug)}";
        await using var markEmail = await OpenDatabase(cancellationToken);
        await using var markCommand = markEmail.CreateCommand();
        markCommand.CommandText = "UPDATE fundraiser_applications SET goal_email_sent_at=$sent,updated_at=$sent WHERE fundraiser_id=$fundraiser AND goal_email_sent_at IS NULL";
        markCommand.Parameters.AddWithValue("$sent", DateTimeOffset.UtcNow.ToString("O"));
        markCommand.Parameters.AddWithValue("$fundraiser", fundraiserId);
        if (await markCommand.ExecuteNonQueryAsync(cancellationToken) > 0)
            await SendNotificationEmail(goalEmailAddress, "Your KindWell fundraiser reached its goal", $"Hello {goalEmailName},\n\nCongratulations! Your fundraiser, {goalEmailTitle}, has reached its goal.\n\nTo apply for withdrawal, please visit:\n{publicBase}/withdrawal\n\nUse this fundraiser link: {link}\n\nThe KindWell Team.");
    }
    return "succeeded";
}

bool SecureEquals(string left, string right)
{
    var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
    var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
    return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
}

async Task<bool> IsValidRequestToken(HttpContext context, IAntiforgery antiforgery)
{
    try { await antiforgery.ValidateRequestAsync(context); return true; }
    catch (AntiforgeryValidationException) { return false; }
}

string? ValidateFundraiser(FundraiserInput? input)
{
    if (input is null || string.IsNullOrWhiteSpace(input.Title) || input.Title.Trim().Length > 100) return "Add a title of 1 to 100 characters.";
    if (string.IsNullOrWhiteSpace(input.Summary) || input.Summary.Trim().Length > 220) return "Add a short description of up to 220 characters.";
    if (string.IsNullOrWhiteSpace(input.Story) || input.Story.Trim().Length > 12000) return "Add a story of up to 12,000 characters.";
    if (string.IsNullOrWhiteSpace(input.Image) || input.Image.Length > 500) return "Add a valid campaign image.";
    if (string.IsNullOrWhiteSpace(input.OrganizerName) || input.OrganizerName.Trim().Length > 100) return "Add a fundraiser organizer name up to 100 characters.";
    if (input.OrganizerLocation.Length > 120) return "Keep the organizer location under 120 characters.";
    if (input.OrganizerProfileImage.Length > 500) return "Use a valid profile image URL.";
    if (input.OrganizerBio.Length > 500) return "Keep the organizer bio under 500 characters.";
    if (!fundraiserCategories.Contains(input.Category, StringComparer.Ordinal)) return "Choose a valid fundraiser category.";
    if (input.Goal < 100 || input.Goal > 100_000_000) return "Set a goal between $1 and $1,000,000.";
    if (input.ReportedRaised < 0 || input.ReportedRaised > 100_000_000) return "Set prior support between $0 and $1,000,000.";
    if (input.ReportedDonationCount < 0 || input.ReportedDonationCount > 1_000_000) return "Set the number of prior gifts between 0 and 1,000,000.";
    return null;
}

void AddFundraiserParameters(SqliteCommand command, FundraiserInput input, string slug)
{
    command.Parameters.AddWithValue("$slug", slug);
    command.Parameters.AddWithValue("$title", input.Title.Trim());
    command.Parameters.AddWithValue("$summary", input.Summary.Trim());
    command.Parameters.AddWithValue("$story", input.Story.Trim());
    command.Parameters.AddWithValue("$image", input.Image.Trim());
    command.Parameters.AddWithValue("$category", input.Category);
    command.Parameters.AddWithValue("$organizer_name", input.OrganizerName.Trim());
    command.Parameters.AddWithValue("$organizer_location", input.OrganizerLocation.Trim());
    command.Parameters.AddWithValue("$organizer_profile_image", input.OrganizerProfileImage.Trim());
    command.Parameters.AddWithValue("$organizer_bio", input.OrganizerBio.Trim());
    command.Parameters.AddWithValue("$goal", input.Goal);
    command.Parameters.AddWithValue("$reported_raised", input.ReportedRaised);
    command.Parameters.AddWithValue("$reported_donation_count", input.ReportedDonationCount);
    command.Parameters.AddWithValue("$published", input.Published ? 1 : 0);
    command.Parameters.AddWithValue("$featured", input.Featured ? 1 : 0);
}

string Slugify(string value)
{
    var slug = string.Join('-', value.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(part => new string(part.Where(char.IsLetterOrDigit).ToArray())).Where(part => part.Length > 0));
    return slug.Length > 70 ? slug[..70].TrimEnd('-') : slug;
}

object ReadFundraiser(SqliteDataReader reader)
{
    var index = 0;
    return new
    {
        slug = reader.GetString(index++),
        title = reader.GetString(index++),
        summary = reader.GetString(index++),
        story = reader.GetString(index++),
        image = reader.GetString(index++),
        goal = reader.GetInt64(index++),
        raised = reader.GetInt64(index++),
        donations = reader.GetInt64(index++),
        reportedRaised = reader.GetInt64(index++),
        reportedDonations = reader.GetInt64(index++),
        category = reader.GetString(index++),
        organizerName = reader.GetString(index++),
        organizerLocation = reader.GetString(index++),
        organizerProfileImage = reader.GetString(index++),
        organizerBio = reader.GetString(index++)
    };
}

async Task<long?> GetCurrentApplicationId(HttpContext context, CancellationToken cancellationToken)
{
    var token = context.Request.Cookies["kindwell.application"];
    if (string.IsNullOrWhiteSpace(token) || token.Length > 128) return null;
    var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id FROM fundraiser_applications WHERE resume_token_hash=$token AND status IN ('draft','needs_information')";
    command.Parameters.AddWithValue("$token", tokenHash);
    var result = await command.ExecuteScalarAsync(cancellationToken);
    return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
}

async Task<object?> ReadCurrentApplication(HttpContext context, CancellationToken cancellationToken, string? providedToken = null)
{
    var token = providedToken ?? context.Request.Cookies["kindwell.application"];
    if (string.IsNullOrWhiteSpace(token) || token.Length > 128) return null;
    var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    await using var db = await OpenDatabase(cancellationToken);
    await using var command = db.CreateCommand();
    command.CommandText = """
        SELECT id,reference_code,status,current_step,name,country,address,phone,email,title,category,beneficiary_name,beneficiary_country,
               beneficiary_relationship,target_amount_minor,target_currency,short_description,story,identity_status,persona_inquiry_id,
               persona_hosted_url,identity_number,identity_method,request_more_info
        FROM fundraiser_applications WHERE resume_token_hash=$token
        """;
    command.Parameters.AddWithValue("$token", tokenHash);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) return null;
    var id = reader.GetInt64(0);
    var application = new
    {
        id,
        reference = reader.GetString(1),
        status = reader.GetString(2),
        currentStep = reader.GetInt32(3),
        name = reader.IsDBNull(4) ? "" : reader.GetString(4),
        country = reader.IsDBNull(5) ? "" : reader.GetString(5),
        address = reader.IsDBNull(6) ? "" : reader.GetString(6),
        phone = reader.IsDBNull(7) ? "" : reader.GetString(7),
        email = reader.IsDBNull(8) ? "" : reader.GetString(8),
        title = reader.IsDBNull(9) ? "" : reader.GetString(9),
        category = reader.IsDBNull(10) ? "" : reader.GetString(10),
        beneficiaryName = reader.IsDBNull(11) ? "" : reader.GetString(11),
        beneficiaryCountry = reader.IsDBNull(12) ? "" : reader.GetString(12),
        beneficiaryRelationship = reader.IsDBNull(13) ? "" : reader.GetString(13),
        targetAmount = reader.IsDBNull(14) ? (decimal?)null : reader.GetInt64(14) / 100m,
        currency = reader.IsDBNull(15) ? "" : reader.GetString(15),
        shortDescription = reader.IsDBNull(16) ? "" : reader.GetString(16),
        story = reader.IsDBNull(17) ? "" : reader.GetString(17),
        identityStatus = reader.GetString(18),
        personaInquiryId = reader.IsDBNull(19) ? "" : reader.GetString(19),
        personaHostedUrl = reader.IsDBNull(20) ? "" : reader.GetString(20),
        identityNumber = reader.IsDBNull(21) ? "" : reader.GetString(21),
        identityMethod = reader.IsDBNull(22) ? "" : reader.GetString(22),
        requestMoreInfo = reader.IsDBNull(23) ? "" : reader.GetString(23)
    };
    await reader.CloseAsync();
    var files = new List<object>();
    await using (var fileQuery = db.CreateCommand())
    {
        fileQuery.CommandText = "SELECT id,kind,original_name,content_type,created_at FROM fundraiser_application_files WHERE application_id=$id ORDER BY id";
        fileQuery.Parameters.AddWithValue("$id", id);
        await using var fileReader = await fileQuery.ExecuteReaderAsync(cancellationToken);
        while (await fileReader.ReadAsync(cancellationToken))
            files.Add(new { id = fileReader.GetInt64(0), kind = fileReader.GetString(1), name = fileReader.GetString(2), contentType = fileReader.GetString(3), createdAt = fileReader.GetString(4), url = $"/api/applications/current/files/{fileReader.GetInt64(0)}" });
    }
    return new { application, files };
}

async Task WriteApplicationAudit(SqliteConnection db, long? applicationId, string entityType, long entityId, string actor, string action, string details, CancellationToken cancellationToken, SqliteTransaction? transaction = null)
{
    await using var command = db.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO fundraiser_audit_log(application_id,entity_type,entity_id,actor,action,details,created_at) VALUES($application,$type,$id,$actor,$action,$details,$date)";
    command.Parameters.AddWithValue("$application", (object?)applicationId ?? DBNull.Value);
    command.Parameters.AddWithValue("$type", entityType);
    command.Parameters.AddWithValue("$id", entityId);
    command.Parameters.AddWithValue("$actor", actor);
    command.Parameters.AddWithValue("$action", action);
    command.Parameters.AddWithValue("$details", details);
    command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
    await command.ExecuteNonQueryAsync(cancellationToken);
}

async Task<bool> SendNotificationEmail(string to, string subject, string body)
{
    var host = Environment.GetEnvironmentVariable("SMTP_HOST");
    if (string.IsNullOrWhiteSpace(host))
    {
        app.Logger.LogWarning("No notification email was sent because SMTP_HOST is not configured.");
        return false;
    }
    var portText = Environment.GetEnvironmentVariable("SMTP_PORT");
    var port = 587;
    if (!string.IsNullOrWhiteSpace(portText) && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
    {
        app.Logger.LogError("SMTP_PORT must be a valid TCP port; no notification email was sent.");
        return false;
    }
    try
    {
        var from = Environment.GetEnvironmentVariable("SMTP_FROM") ?? "hello@kindwell.care";
        using var client = new System.Net.Mail.SmtpClient(host, port)
        {
            EnableSsl = Environment.GetEnvironmentVariable("SMTP_SSL") != "false",
            Timeout = 15000
        };
        if (Environment.GetEnvironmentVariable("SMTP_USER") is { Length: > 0 } user)
            client.Credentials = new System.Net.NetworkCredential(user, Environment.GetEnvironmentVariable("SMTP_PASSWORD"));
        using var message = new System.Net.Mail.MailMessage(from, to, subject, body);
        await client.SendMailAsync(message);
        return true;
    }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "KindWell notification email delivery failed.");
        return false;
    }
}

record FundraiserInput(string Title, string Summary, string Story, string Image, long Goal, long ReportedRaised, long ReportedDonationCount, bool Published, bool Featured, string Category, string OrganizerName, string OrganizerLocation, string OrganizerProfileImage, string OrganizerBio);
record CampaignUpdateInput(string Title, string Body);
record ApplicationStepInput(int Step, string? Name, string? Country, string? Address, string? Phone, string? Email, string? Title, string? Category, string? BeneficiaryName, string? BeneficiaryCountry, string? BeneficiaryRelationship, decimal? TargetAmount, string? Currency, string? ShortDescription, string? Story, string? IdentityNumber, string? IdentityMethod);
record ApplicationReviewInput(string? Message);
record WithdrawalRequestInput(string? FundraiserLink, string? Phone, string? SocialPlatform, string? SocialHandle, string? PaymentMethod, string? PaymentDetails);
record WithdrawalStatusInput(string? Status);
/// <summary>Comment text and public name supplied by a visitor.</summary>
sealed record CreateCommentRequest(string? Name, string? Email, string? Body);
/// <summary>Payload for the Contact Us form.</summary>
sealed record CreateContactRequest(string? Name, string? Email, string? Subject, string? Message);
sealed record CommentModerationInput(bool Hidden, string? Reply);
sealed record ContactStatusInput(string? Status);
sealed record MessageReplyInput(string? Message);
/// <summary>A public comment and its author's name.</summary>
sealed record CommentResponse(long Id, string Name, string Body, DateTimeOffset CreatedAt);
/// <summary>A comment for administrators, including any legacy private email.</summary>
sealed record AdminCommentResponse(long Id, string Campaign, string Slug, string Name, string Email, string Body, DateTimeOffset CreatedAt, bool Published, bool Hidden, string AdminReply);
record SeedCampaign(string Title, string Summary, string Story, string Image, long Goal, string Category);
