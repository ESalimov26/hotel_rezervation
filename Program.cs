using System.Security.Claims;
using System.Threading.RateLimiting;
using AuroraHotel.Data;
using AuroraHotel.Endpoints;
using AuroraHotel.Models;
using AuroraHotel.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var dataDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
Directory.CreateDirectory(dataDirectory);
var dbFile = Environment.GetEnvironmentVariable("AURORA_DB_PATH") ?? Path.Combine(dataDirectory, "hotel.db");
builder.Services.AddDbContext<HotelDbContext>(o => o.UseSqlite($"Data Source={dbFile};Foreign Keys=True;Default Timeout=15"));
builder.Services.Configure<HotelOptions>(builder.Configuration.GetSection("Hotel"));
builder.Services.AddSingleton<HotelClock>();
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<IPasswordHasher<HotelUser>, PasswordHasher<HotelUser>>();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "AuroraHotel.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.OnRejected = async (context, token) =>
        await context.HttpContext.Response.WriteAsJsonAsync(new { error = "Твърде много опити за вход. Опитайте след една минута." }, token);
});

var app = builder.Build();
await DatabaseInitializer.Initialize(app.Services);
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers["Cache-Control"] = "no-store";
    try { await next(); }
    catch (ApiException ex)
    { context.Response.StatusCode = ex.Status; await context.Response.WriteAsJsonAsync(new { error = ex.Message, errors = ex.Errors }); }
    catch (BadHttpRequestException)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = "Невалидни данни във формуляра. Проверете задължителните полета, числата и формата на заявката." });
    }
    catch (DbUpdateException ex)
    {
        app.Logger.LogWarning(ex, "Database constraint prevented a write.");
        context.Response.StatusCode = 409;
        await context.Response.WriteAsJsonAsync(new { error = "Записът не може да бъде запазен: дублирани или свързани данни. Проверете въведената информация." });
    }
    catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
    { context.Response.StatusCode = 409; await context.Response.WriteAsJsonAsync(new { error = "Друга операция променя данните. Изчакайте малко и опитайте отново." }); }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unexpected application error.");
        context.Response.StatusCode = 500;
        await context.Response.WriteAsJsonAsync(new { error = "Възникна грешка при обработката. Опитайте отново." });
    }
});
app.UseAuthentication();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api")) { await next(); return; }
    if (context.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
    {
        if (context.Request.Headers["X-Requested-With"] != "AuroraHotel")
            throw new ApiException("Невалидна заявка. Обновете страницата и опитайте отново.", 403);
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var url)
            || !string.Equals(url.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException("Заявката трябва да бъде изпратена от приложението.", 403);
    }
    if (int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
    {
        var db = context.RequestServices.GetRequiredService<HotelDbContext>();
        var clock = context.RequestServices.GetRequiredService<HotelClock>();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user is not null && ApiSupport.HasAccess(user, clock.Today)) context.Items["HotelUser"] = user;
        else await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
    var path = context.Request.Path.Value;
    if (path is not ("/api/auth/me" or "/api/auth/login" or "/api/health") && context.Items["HotelUser"] is null)
        throw new ApiException("Моля, влезте с активен служебен профил.", 401);
    await next();
});

app.MapGet("/api/health", () => Results.Ok(new { ok = true, implementation = "aspnet" }));
app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapClientEndpoints();
app.MapRoomEndpoints();
app.MapReservationEndpoints();
app.MapDashboardEndpoints();
app.Map("/api/{**path}", () => Results.NotFound(new { error = "Адресът не е намерен." }));
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapFallbackToFile("index.html");
app.Run();

public partial class Program { }
