using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Anka.Components;
using Anka;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 60L * 1024 * 1024);
builder.Services.AddProblemDetails();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped<UiText>();
builder.Services.AddSingleton<AnkaAccountService>();
builder.Services.AddDataProtection().SetApplicationName("ANKA-Reader")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath,"App_Data","keys")));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options=>{
        options.Cookie.Name="Anka.Session";
        options.Cookie.HttpOnly=true;
        options.Cookie.SecurePolicy=CookieSecurePolicy.Always;
        options.Cookie.SameSite=SameSiteMode.Strict;
        options.ExpireTimeSpan=TimeSpan.FromDays(14);
        options.SlidingExpiration=true;
        // Revalidate every authenticated cookie against current SQLite account state.
        // A disabled account or revoked role must not retain a valid session for 14 days.
        options.Events.OnValidatePrincipal=async context=>{
            var id=context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var role=context.Principal?.FindFirst(ClaimTypes.Role)?.Value;
            var accounts=context.HttpContext.RequestServices.GetRequiredService<AnkaAccountService>();
            if(string.IsNullOrWhiteSpace(id)||string.IsNullOrWhiteSpace(role)||
               !await accounts.IsCurrentRoleAsync(id,role)){
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
        options.Events.OnRedirectToLogin=context=>{
            if(context.Request.Path.StartsWithSegments("/api")) {
                context.Response.StatusCode=401;
                return Task.CompletedTask;
            }
            context.Response.Redirect("/account");
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied=context=>{
            context.Response.StatusCode=403;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRateLimiter(options=>{
    options.RejectionStatusCode=429;
    options.AddPolicy("account",context=>System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString()??"unknown",
        _=>new System.Threading.RateLimiting.FixedWindowRateLimiterOptions{
            PermitLimit=8,Window=TimeSpan.FromMinutes(2),QueueLimit=0,AutoReplenishment=true
        }));
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<EpubReadingService>();
builder.Services.AddHttpClient("wikisource", client => {
    client.Timeout=TimeSpan.FromSeconds(35);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AnkaReader/1.0 (https://anka.iyashil.com/; public-domain book catalog)");
});
builder.Services.AddSingleton<CatalogImporter>();
builder.Services.AddHostedService<CatalogSeedWorker>();
builder.Services.AddHostedService<AzerbaijaniBookSeedWorker>();
Directory.CreateDirectory(Path.Combine(builder.Environment.ContentRootPath,"App_Data","keys"));
var app = builder.Build();
app.UseExceptionHandler();
// Baseline browser hardening for catalog, reader and publisher responses.
// Do not set a global CSP here: Blazor interactive circuits and EPUB rendering
// require a separately tested policy before enforcing script/style restrictions.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
        // Prevent third-party framing of login, publisher and admin screens.
        context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
        context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
        // Account, publisher and administrator API responses may contain private data.
        // Prevent intermediary and browser caches from retaining these responses.
        if (context.Request.Path.StartsWithSegments("/api/account") ||
            context.Request.Path.StartsWithSegments("/api/admin") ||
            context.Request.Path.StartsWithSegments("/api/publisher") ||
            context.Request.Path.StartsWithSegments("/api/me"))
        {
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Pragma"] = "no-cache";
        }
        return Task.CompletedTask;
    });
    await next();
});
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

// SQLite and uploaded EPUB files live outside wwwroot and survive IIS redeployments.
var dataDirectory = Path.Combine(app.Environment.ContentRootPath, "App_Data");
var storage = Path.Combine(dataDirectory, "epubs");
Directory.CreateDirectory(storage);
var databaseFile = Path.Combine(dataDirectory, "anka.db");
var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = databaseFile,
    Mode = SqliteOpenMode.ReadWriteCreate,
    Pooling = true,
    DefaultTimeout = 30
}.ToString();
await using (var db = new SqliteConnection(connectionString))
{
    await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS books (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            author TEXT NOT NULL,
            language TEXT NOT NULL,
            original_script TEXT NOT NULL,
            filename TEXT NOT NULL,
            bytes INTEGER NOT NULL,
            created_utc TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_books_title ON books(title);
        """;
    await cmd.ExecuteNonQueryAsync();
}

await app.Services.GetRequiredService<AnkaAccountService>().EnsureCreatedAsync();
// One-time first-admin secret is generated on the IIS server, NEVER sent to visitors.
// Operators can read this file locally via PowerShell, then remove it after activation.
var firstAdminSetupFile=Path.Combine(dataDirectory,"admin-setup-key.txt");
if(await app.Services.GetRequiredService<AnkaAccountService>().HasActiveAdminAsync())
{
    if(File.Exists(firstAdminSetupFile))File.Delete(firstAdminSetupFile);
}
else if(!File.Exists(firstAdminSetupFile))
{
    await File.WriteAllTextAsync(firstAdminSetupFile,Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
}

static bool SameOrigin(HttpRequest request)
{
    var origin=request.Headers.Origin.ToString();
    if(!string.IsNullOrEmpty(origin)){
        return Uri.TryCreate(origin,UriKind.Absolute,out var uri) &&
            uri.Scheme==request.Scheme && uri.Authority.Equals(request.Host.Value,StringComparison.OrdinalIgnoreCase);
    }
    return request.Headers["Sec-Fetch-Site"].ToString()=="same-origin";
}
app.MapPost("/api/account/register",async (HttpContext context,AnkaAccountService accounts,AnkaCredentials input)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var (ok,error)=await accounts.RegisterAsync(input.Email??"",input.Name??"",input.Password??"");
    return ok?Results.Ok(new{ok=true}):Results.BadRequest(new{error});
}).RequireRateLimiting("account");
app.MapPost("/api/account/login",async (HttpContext context,AnkaAccountService accounts,AnkaCredentials input)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var account=await accounts.AuthenticateAsync(input.Email??"",input.Password??"");
    if(account is null)return Results.Json(new{error="Invalid credentials."},statusCode:401);
    var identity=new ClaimsIdentity(new[]{
        new Claim(ClaimTypes.NameIdentifier,account.Value.Id),
        new Claim(ClaimTypes.Name,account.Value.Name),
        new Claim(ClaimTypes.Role,account.Value.Role)
    },CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(identity));
    return Results.Ok(new{ok=true,role=account.Value.Role});
}).RequireRateLimiting("account");

if(app.Environment.IsDevelopment() &&
   string.Equals(Environment.GetEnvironmentVariable("ANKA_ENABLE_LOCAL_TEST_LOGIN"), "true", StringComparison.OrdinalIgnoreCase))
{
    app.MapPost("/api/account/test-login",async(HttpContext context,AnkaAccountService accounts,AnkaTestLogin input)=>{
        // Deliberately unavailable in Production; development loopback only.
        if(!System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress??System.Net.IPAddress.None) ||
           !(string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
             (System.Net.IPAddress.TryParse(context.Request.Host.Host, out var hostIp) && System.Net.IPAddress.IsLoopback(hostIp))))
            return Results.StatusCode(403);
        if(!SameOrigin(context.Request)||input.Pin!="1234")return Results.StatusCode(403);
        var account=await accounts.FindLocalTestAccountAsync(input.Email??"");
        if(account is null)return Results.Json(new{error="Unknown test account"},statusCode:401);
        var identity=new ClaimsIdentity(new[]{
            new Claim(ClaimTypes.NameIdentifier,account.Value.Id),
            new Claim(ClaimTypes.Name,account.Value.Name),
            new Claim(ClaimTypes.Role,account.Value.Role)
        },CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(identity));
        return Results.Ok(new{ok=true});
    }).RequireRateLimiting("account");
}
app.MapPost("/api/account/logout",async (HttpContext context)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    await context.SignOutAsync();
    return Results.Ok(new{ok=true});
}).RequireAuthorization();
app.MapGet("/api/account/me",(ClaimsPrincipal user)=>Results.Ok(new{
    authenticated=user.Identity?.IsAuthenticated==true,
    name=user.Identity?.Name,
    role=user.FindFirst(ClaimTypes.Role)?.Value
})).RequireRateLimiting("account");
app.MapGet("/api/me/shelf",async (ClaimsPrincipal user,AnkaAccountService accounts)=>{
    var id=user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    return id is null?Results.Unauthorized():Results.Ok(await accounts.ShelfAsync(id));
}).RequireAuthorization().RequireRateLimiting("account");
app.MapPost("/api/me/shelf/{bookId:guid}",async (Guid bookId,HttpContext context,AnkaAccountService accounts)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var id=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(id is null)return Results.Unauthorized();
    if(!await accounts.CanReadAsync(id,bookId.ToString()))return Results.StatusCode(403);
    await accounts.AddToShelfAsync(id,bookId.ToString());
    return Results.Ok(new{ok=true});
}).RequireAuthorization().RequireRateLimiting("account");

app.MapPost("/api/admin/bootstrap",async(HttpContext context,AnkaAccountService accounts)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    if(await accounts.HasActiveAdminAsync())return Results.StatusCode(410);
    var secret=Environment.GetEnvironmentVariable("ANKA_ADMIN_SETUP_KEY");
    if(string.IsNullOrWhiteSpace(secret)&&File.Exists(firstAdminSetupFile))
        secret=await File.ReadAllTextAsync(firstAdminSetupFile);
    secret=secret?.Trim();
    if(string.IsNullOrWhiteSpace(secret)||secret.Length<32)return Results.StatusCode(503);
    var provided=context.Request.Headers["X-Anka-Setup-Key"].ToString();
    if(secret.Length!=provided.Length||!CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(secret),Encoding.UTF8.GetBytes(provided)))return Results.StatusCode(403);
    var userId=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(userId is null)return Results.Unauthorized();
    var promoted=await accounts.BootstrapAdminAsync(userId);
    if(promoted && File.Exists(firstAdminSetupFile))File.Delete(firstAdminSetupFile);
    return promoted?Results.Ok(new{ok=true}):Results.BadRequest();
}).RequireAuthorization().RequireRateLimiting("account");
app.MapPost("/api/publisher/request",async(HttpContext context,AnkaAccountService accounts,AnkaRightsRequest request)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var id=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    return id is not null&&await accounts.RequestPublisherAsync(id,request.Statement??"")?
        Results.Ok(new{ok=true}):Results.BadRequest(new{error="A statement of at least 12 characters is required."});
}).RequireAuthorization().RequireRateLimiting("account");
app.MapGet("/api/admin/publishers",async(HttpContext context,AnkaAccountService accounts)=>{
    var admin=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(admin is null||!await accounts.IsCurrentRoleAsync(admin,"Admin"))return Results.Forbid();
    return Results.Ok(await accounts.PublisherRequestsAsync());
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapPost("/api/admin/publishers/{id:guid}/review",async(Guid id,HttpContext context,AnkaAccountService accounts,AnkaReview review)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var reviewer=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(reviewer is null||!await accounts.IsCurrentRoleAsync(reviewer,"Admin"))return Results.Forbid();
    // A reviewer must not approve or reject their own publisher application.
    // This check is independent of the role claim stored in the login cookie.
    if(string.Equals(reviewer,id.ToString(),StringComparison.OrdinalIgnoreCase))return Results.Forbid();
    return await accounts.ReviewPublisherAsync(id.ToString(),reviewer,review.Approve)?Results.Ok(new{ok=true}):Results.NotFound();
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapGet("/api/publisher/my-submissions",async(HttpContext context,AnkaAccountService accounts)=>{
    var userId=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(userId is null)return Results.Unauthorized();
    if(!await accounts.IsCurrentRoleAsync(userId,"Publisher") &&
       !await accounts.IsCurrentRoleAsync(userId,"Admin"))return Results.Forbid();
    return Results.Ok(await accounts.MyBookSubmissionsAsync(userId));
}).RequireAuthorization(policy=>policy.RequireRole("Publisher","Admin")).RequireRateLimiting("account");
// Raw PDF upload: bounded streaming avoids buffering arbitrary multipart bodies.
app.MapPost("/api/publisher/submissions/{id:guid}/evidence",async(Guid id,HttpContext context,AnkaAccountService accounts)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var actor=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(actor is null)return Results.Unauthorized();
    if(!await accounts.IsCurrentRoleAsync(actor,"Publisher") && !await accounts.IsCurrentRoleAsync(actor,"Admin"))return Results.Forbid();
    const int limit=5*1024*1024;
    if(!string.Equals(context.Request.ContentType,"application/pdf",StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(415);
    if(context.Request.ContentLength>limit)return Results.StatusCode(413);
    using var buffer=new MemoryStream();
    var chunk=new byte[81920];
    int count;
    while((count=await context.Request.Body.ReadAsync(chunk.AsMemory(),context.RequestAborted))!=0){
        if(buffer.Length+count>limit)return Results.StatusCode(413);
        buffer.Write(chunk,0,count);
    }
    var evidenceId=await accounts.AddBookRightsEvidenceAsync(id.ToString(),actor,buffer.ToArray());
    return evidenceId is null?Results.BadRequest(new{error="Evidence rejected."}):Results.Ok(new{id=evidenceId});
}).RequireAuthorization(policy=>policy.RequireRole("Publisher","Admin")).RequireRateLimiting("account");
app.MapGet("/api/publisher/submissions/{id:guid}/evidence",async(Guid id,HttpContext context,AnkaAccountService accounts)=>{
    var actor=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(actor is null)return Results.Unauthorized();
    if(!await accounts.IsCurrentRoleAsync(actor,"Publisher") && !await accounts.IsCurrentRoleAsync(actor,"Admin"))return Results.Forbid();
    context.Response.Headers["Cache-Control"]="private, no-store";
    return Results.Ok(await accounts.ListBookRightsEvidenceAsync(id.ToString(),actor));
}).RequireAuthorization(policy=>policy.RequireRole("Publisher","Admin")).RequireRateLimiting("account");
app.MapGet("/api/publisher/evidence/{id:guid}",async(Guid id,HttpContext context,AnkaAccountService accounts)=>{
    var actor=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(actor is null)return Results.Unauthorized();
    var pdf=await accounts.ReadBookRightsEvidenceAsync(id.ToString("N"),actor);
    if(pdf is null)return Results.NotFound();
    context.Response.Headers["Cache-Control"]="private, no-store";
    context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'";
    return Results.File(pdf,"application/pdf",fileDownloadName:"rights-evidence.pdf");
}).RequireAuthorization(policy=>policy.RequireRole("Publisher","Admin")).RequireRateLimiting("account");
app.MapGet("/api/admin/submissions",async(HttpContext context,AnkaAccountService accounts)=>{
    var admin=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(admin is null||!await accounts.IsCurrentRoleAsync(admin,"Admin"))return Results.Forbid();
    return Results.Ok(await accounts.BookSubmissionsAsync());
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapPost("/api/admin/submissions/{id:guid}/review",async(Guid id,HttpContext context,AnkaAccountService accounts,AnkaReview review)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var reviewer=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(reviewer is null||!await accounts.IsCurrentRoleAsync(reviewer,"Admin"))return Results.Forbid();
    return await accounts.ReviewBookAsync(id.ToString(),reviewer,review.Approve)?Results.Ok(new{ok=true}):Results.NotFound();
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapGet("/api/books/{id:guid}/editions",async(Guid id,HttpContext context,AnkaAccountService accounts)=>{
    // Edition visibility is revocable, just like the public catalog.
    context.Response.Headers["Cache-Control"]="no-store";
    return Results.Ok(await accounts.OtherEditionsAsync(id.ToString()));
});
app.MapPost("/api/admin/editions/{id:guid}/link",async(Guid id,HttpContext context,AnkaAccountService accounts,AnkaEditionLink request)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var reviewer=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(reviewer is null||!await accounts.IsCurrentRoleAsync(reviewer,"Admin"))return Results.Forbid();
    if(!Guid.TryParse(request.WorkId,out var target))return Results.BadRequest();
    return await accounts.LinkEditionAsync(id.ToString(),target.ToString())?Results.Ok(new{ok=true}):Results.NotFound();
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapPost("/api/admin/books/{id:guid}/access",async(Guid id,HttpContext context,AnkaAccountService accounts,AnkaAccessRequest request)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var admin=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(admin is null||!await accounts.IsCurrentRoleAsync(admin,"Admin"))return Results.Forbid();
    return await accounts.SetBookAccessAsync(id.ToString(),request.Manual)?Results.Ok(new{ok=true}):Results.NotFound();
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapPost("/api/admin/books/{id:guid}/grant",async(Guid id,HttpContext context,AnkaAccountService accounts,AnkaGrantRequest request)=>{
    if(!SameOrigin(context.Request))return Results.StatusCode(403);
    var admin=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(admin is null||!await accounts.IsCurrentRoleAsync(admin,"Admin"))return Results.Forbid();
    return await accounts.GrantBookToEmailAsync(request.Email??"",id.ToString(),admin,request.Reason??"")?
        Results.Ok(new{ok=true}):Results.NotFound();
}).RequireAuthorization(policy=>policy.RequireRole("Admin")).RequireRateLimiting("account");
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", app = "Anka", framework = "Blazor Server" }));
app.MapGet("/api/catalog/status", async () =>
{
    var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using var db = new SqliteConnection(connectionString);
    await db.OpenAsync();
    await using var command = db.CreateCommand();
    command.CommandText = "SELECT id FROM books";
    await using var r = await command.ExecuteReaderAsync();
    while (await r.ReadAsync()) imported.Add(r.GetString(0));
    var items = SampleCatalog.Items.Select(x => new {
        x.Slug, x.Title,
        imported = imported.Contains(CatalogImporter.BookId(x).ToString()) &&
                   File.Exists(Path.Combine(storage, CatalogImporter.BookId(x).ToString("N")+".epub")),
        source = x.SourceUrl
    }).ToList();
    return Results.Ok(new { total=items.Count, ready=items.Count(x=>x.imported), books=items });
});
app.MapGet("/api/books/{id:guid}/reading-status", async (Guid id, HttpContext context, AnkaAccountService accounts, EpubReadingService reader) =>
{
    // Reader diagnostics may contain private EPUB metadata. Apply cache protection
    // before authorization so denied responses cannot be stored either.
    context.Response.Headers["Cache-Control"] = "private, no-store";
    context.Response.Headers["Pragma"] = "no-cache";
    if (!await accounts.CanReadAsync(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, id.ToString()))
        return Results.StatusCode(403);
    try
    {
        var book=await reader.OpenAsync(id);
        return Results.Ok(new { id, title=book.Title, pages=book.Pages.Count, characters=book.Pages.Sum(p=>p.Paragraphs.Sum(t=>t.Length)), firstPage=book.Pages.Count > 0 ? book.Pages[0].Paragraphs.Count : 0 });
    }
    catch(FileNotFoundException){ return Results.NotFound(new {error="Book not found"}); }
    catch(InvalidDataException){ return Results.Problem("EPUB cannot be parsed",statusCode:422); }
}).RequireRateLimiting("account");
app.MapGet("/api/books", async (HttpContext context) =>
{
    // Publication authorization can change after a catalog response is issued.
    context.Response.Headers["Cache-Control"] = "no-store";
    var books = new List<BookListItem>();
    await using var db = new SqliteConnection(connectionString);
    await db.OpenAsync();
    await using var cmd = new SqliteCommand("""
        SELECT b.id,b.title,b.author,b.language,b.original_script,b.bytes,COALESCE(w.category,'General')
        FROM books b LEFT JOIN anka_editions e ON e.book_id=b.id
        LEFT JOIN anka_works w ON w.id=e.work_id
        WHERE NOT EXISTS (SELECT 1 FROM anka_book_moderation m WHERE m.book_id=b.id AND (m.state IS NOT 'approved' OR NOT EXISTS(SELECT 1 FROM anka_users publisher_account WHERE publisher_account.id=m.uploader_id AND publisher_account.disabled=0 AND (publisher_account.role='Admin' OR (publisher_account.role='Publisher' AND EXISTS(SELECT 1 FROM anka_publisher_requests publisher_request WHERE publisher_request.user_id=publisher_account.id AND publisher_request.state='approved'))))))
        ORDER BY b.created_utc DESC
        """, db);
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        books.Add(new BookListItem(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),r.GetString(6)));
    return Results.Ok(books);
});
app.MapGet("/api/books/{id:guid}/file", async (Guid id,HttpContext context,AnkaAccountService accounts) =>
{
    // EPUB access can be revoked; prevent browsers and intermediary caches from retaining private files.
    context.Response.Headers["Cache-Control"] = "private, no-store";
    context.Response.Headers["Pragma"] = "no-cache";
    // EPUBs are untrusted publisher uploads: never allow content-type sniffing.
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    if(!await accounts.CanReadAsync(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value,id.ToString()))return Results.StatusCode(403);
    await using var db = new SqliteConnection(connectionString);
    await db.OpenAsync();
    await using var cmd = new SqliteCommand("SELECT filename FROM books WHERE id=@id", db);
    cmd.Parameters.AddWithValue("@id", id.ToString());
    var name = await cmd.ExecuteScalarAsync() as string;
    if (name is null) return Results.NotFound();
    // Never trust a filename read from SQLite as a filesystem path. Uploaded
    // assets use only the generated GUID filename, not publisher-supplied paths.
    // Reject legacy/corrupted rows rather than serving files outside App_Data/epubs.
    if (!string.Equals(name, id.ToString("N") + ".epub", StringComparison.OrdinalIgnoreCase))
        return Results.NotFound();
    var path = Path.Combine(storage, name);
    // A valid GUID filename is not sufficient if an attacker replaces the file
    // with a symlink or other filesystem reparse point. Never follow such links.
    var file = new FileInfo(path);
    if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
        return Results.NotFound();
    return Results.File(path, "application/epub+zip", enableRangeProcessing: true);
});
app.MapPost("/api/books", async (HttpRequest request,AnkaAccountService accounts) =>
{
    if (!SameOrigin(request)) return Results.StatusCode(403);
    var uploader=request.HttpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if(uploader is null || !(await accounts.IsCurrentRoleAsync(uploader,"Publisher")||await accounts.IsCurrentRoleAsync(uploader,"Admin")))return Results.StatusCode(403);
    var rightsDeclaration=request.Headers["X-Anka-Rights"].ToString().Trim();
    if(rightsDeclaration.Length<12||rightsDeclaration.Length>2000)return Results.BadRequest(new {error="A publishing-rights declaration is required."});
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "multipart/form-data required" });
    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0 || file.Length > 50L * 1024 * 1024 ||
        !Path.GetExtension(file.FileName).Equals(".epub", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Only EPUB up to 50MB supported." });
    var id = Guid.NewGuid();
    var name = id.ToString("N") + ".epub";
    var path = Path.Combine(storage, name);
    try
    {
        // Include the initial stream copy in cleanup: aborted multipart uploads
        // must not leave partial EPUB files in persistent App_Data storage.
        await using (var dest = File.Create(path)) await file.CopyToAsync(dest);
        using var archive = ZipFile.OpenRead(path);
        // Validate untrusted archive paths and duplicate entries before metadata parsing.
        if (archive.Entries.Count > 15000 || archive.Entries.Sum(e => e.Length) > 200L * 1024 * 1024)
            throw new InvalidDataException("EPUB exceeds limits.");
        var entryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var entryName = entry.FullName;
            if (string.IsNullOrWhiteSpace(entryName) || entryName.StartsWith('/') ||
                entryName.Contains('\\') || entryName.Split('/').Any(part => part is "." or "..") ||
                !entryNames.Add(entryName))
                throw new InvalidDataException("Unsafe or duplicate EPUB archive entry.");
            if (entry.Length > 1024 * 1024 &&
                (entry.CompressedLength == 0 || entry.Length / Math.Max(1L, entry.CompressedLength) > 1000))
                throw new InvalidDataException("EPUB archive expansion ratio exceeds limit.");
        }
        var mime = archive.GetEntry("mimetype") ?? throw new InvalidDataException("EPUB mimetype missing.");
        // The EPUB mimetype is a tiny fixed literal; reject oversized decompressed entries.
        // This avoids reading attacker-controlled multi-megabyte text into memory.
        if (mime.Length > 128)
            throw new InvalidDataException("EPUB mimetype entry is too large.");
        using (var sr = new StreamReader(mime.Open(), Encoding.ASCII))
            if ((await sr.ReadToEndAsync()).Trim() != "application/epub+zip")
                throw new InvalidDataException("Invalid EPUB mimetype.");
        var container = archive.GetEntry("META-INF/container.xml") ?? throw new InvalidDataException("Container missing.");
        // Metadata XML is untrusted publisher input. Bound its decompressed size
        // before parsing to prevent oversized container documents from consuming memory.
        if (container.Length > 1024 * 1024)
            throw new InvalidDataException("EPUB container metadata exceeds 1MB.");
        XDocument xml;
        using (var stream = container.Open())
        using (var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1024 * 1024
        }))
            xml = XDocument.Load(reader);
        var opfPath = xml.Descendants().FirstOrDefault(x => x.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
        if (string.IsNullOrEmpty(opfPath) || opfPath.StartsWith('/') || opfPath.Contains("..") || opfPath.Contains('\\'))
            throw new InvalidDataException("Invalid package path.");
        var opf = archive.GetEntry(opfPath) ?? throw new InvalidDataException("Package missing.");
        if (opf.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("EPUB package metadata exceeds 4MB.");
        XDocument package;
        using (var stream = opf.Open())
        using (var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4 * 1024 * 1024
        }))
            package = XDocument.Load(reader);
        string meta(string tag) => package.Descendants().FirstOrDefault(x => x.Name.LocalName == tag)?.Value.Trim() ?? "";
        string value(string key, string fallback) => string.IsNullOrWhiteSpace(form[key]) ? fallback : form[key].ToString().Trim();
        var title = value("title", meta("title"));
        var author = value("author", meta("creator"));
        var language = value("language", meta("language"));
        var category = value("category","General");
        var description = value("description","");
        var translator = value("translator","");
        var publisherName = value("publisherName","");
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(file.FileName);
        // Accept only the supported edition language/script combinations, even for direct API uploads.
        // An arbitrary language label must not be treated as a verified translation.
        if (language is not ("az-Arab" or "az-Latn" or "tr" or "fa" or "en"))
            throw new InvalidDataException("Unsupported edition language.");
        if (!new[]{"General","Literature","Poetry","History","Children","Science"}.Contains(category))
            throw new InvalidDataException("Invalid book category.");
        if (description.Length>2000||translator.Length>150||publisherName.Length>150)
            throw new InvalidDataException("Metadata too long.");
        if (title.Length > 500 || author.Length > 300 || language.Length > 32)
            throw new InvalidDataException("Metadata too long.");
        await using var db = new SqliteConnection(connectionString);
        await db.OpenAsync();
        await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync();
        await using var cmd = new SqliteCommand("""
          INSERT INTO books (id,title,author,language,original_script,filename,bytes,created_utc)
          VALUES (@id,@title,@author,@language,'auto',@file,@bytes,strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        """, db,transaction);
        cmd.Parameters.AddWithValue("@id", id.ToString());
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@author", author);
        cmd.Parameters.AddWithValue("@language", language);
        cmd.Parameters.AddWithValue("@file", name);
        cmd.Parameters.AddWithValue("@bytes", file.Length);
        await cmd.ExecuteNonQueryAsync();
        await using var rightsCmd = new SqliteCommand("""
          INSERT INTO anka_book_moderation(book_id,uploader_id,rights_statement,state,created_utc)
          VALUES(@id,@uploader,@rights,'pending',strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        """,db,transaction);
        rightsCmd.Parameters.AddWithValue("@id",id.ToString());
        rightsCmd.Parameters.AddWithValue("@uploader",uploader);
        rightsCmd.Parameters.AddWithValue("@rights",rightsDeclaration);
        await rightsCmd.ExecuteNonQueryAsync();
        await using var workCmd = new SqliteCommand("""
          INSERT INTO anka_works(id,title,author,description,category,created_utc)
          VALUES(@id,@title,@author,@description,@category,strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        """,db,transaction);
        workCmd.Parameters.AddWithValue("@id",id.ToString());
        workCmd.Parameters.AddWithValue("@title",title);
        workCmd.Parameters.AddWithValue("@author",author);
        workCmd.Parameters.AddWithValue("@description",description);
        workCmd.Parameters.AddWithValue("@category",category);
        await workCmd.ExecuteNonQueryAsync();
        await using var editionCmd = new SqliteCommand("""
          INSERT INTO anka_editions(book_id,work_id,language,script,content_status,translator,publisher_name)
          VALUES(@id,@id,@language,@script,'unreviewed',@translator,@publisher)
        """,db,transaction);
        editionCmd.Parameters.AddWithValue("@id",id.ToString());
        editionCmd.Parameters.AddWithValue("@language",language);
        editionCmd.Parameters.AddWithValue("@translator",translator);
        editionCmd.Parameters.AddWithValue("@publisher",publisherName);
        editionCmd.Parameters.AddWithValue("@script",language is "az-Arab" or "fa" ? "Arabic" : "Latin");
        await editionCmd.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return Results.Created($"/api/books/{id}/file", new { id, title, state="pending" });
    }
    catch (InvalidDataException e) { File.Delete(path); return Results.BadRequest(new { error = e.Message }); }
    catch (System.Xml.XmlException) { File.Delete(path); return Results.BadRequest(new { error = "Malformed EPUB XML." }); }
    catch { File.Delete(path); throw; }
// Enforce the total HTTP request size before multipart parsing (including chunked bodies).
// The EPUB file limit is 50 MiB; leave 5 MiB for form fields and multipart overhead.
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(55L * 1024 * 1024))
  .RequireAuthorization(policy=>policy.RequireRole("Publisher","Admin")).RequireRateLimiting("account").DisableAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();

public record AnkaTestLogin(string? Email,string? Pin);
public record AnkaRightsRequest(string? Statement);
public record AnkaReview(bool Approve);
public record AnkaEditionLink(string? WorkId);
public record AnkaAccessRequest(bool Manual);
public record AnkaGrantRequest(string? Email,string? Reason);
public record AnkaCredentials(string? Email,string? Password,string? Name);
public record BookListItem(string Id, string Title, string Author, string Language, string Script, long Bytes, string Category="General");
