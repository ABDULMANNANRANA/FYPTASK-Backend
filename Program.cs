// ============================================================
// Program.cs (TASK 4 FIXED + FILTERED version)
// - Duplicate 'using TODOLISTAPI.Models;' removed.
// - All old commented-out generations removed (they were below app.Run()).
// - Active code is IDENTICAL to the verified building version.
// ============================================================
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Text;

using System.Threading.RateLimiting;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;



var builder = WebApplication.CreateBuilder(args);

// =====================================================
// KESTREL - LISTEN ON ALL NETWORK INTERFACES
// =====================================================

// IMPORTANT:
// 0.0.0.0 means the API accepts connections from:
// localhost, LAN IP, phone, etc.

builder.WebHost.UseUrls("http://0.0.0.0:5000");

// =====================================================
// CONTROLLERS
// =====================================================
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Every DateTime the API sends or reads is Pakistan time (+05:00).
        options.JsonSerializerOptions.Converters.Add(new TODOLISTAPI.Services.Json.PakistanDateTimeJsonConverter());
    });
builder.Services.AddScoped<GroupArrivalService>();
builder.Services.AddScoped<TaskRecurrenceService>();
builder.Services.AddScoped<TaskDependencyService>();

// Nearest-member assignment (Feature 8): the sequential offer engine
// plus the backend timeout sweep that enforces response deadlines
// even when every phone is offline (spec §6).
builder.Services.AddScoped<TaskAssignmentService>();

// Task Responsibility & Reliability Analysis — rule-based (no AI/ML),
// read-only historical scoring shown to a creator before they assign
// or forward a task to someone. See Services/TaskReliabilityService.cs.
builder.Services.AddScoped<TaskReliabilityService>();

// Task Attachments: file storage (validation + disk) and the single
// place that decides who may upload / view / download / delete.
builder.Services.AddScoped<TaskAttachmentStorage>();
builder.Services.AddScoped<TaskAttachmentAccess>();

// Custom Task Privacy & Visibility Management: the single widening
// check reused by the task-detail endpoint, task comments (view), and
// task attachments (view). See Services/TaskVisibilityAccess.cs.
builder.Services.AddScoped<TaskVisibilityAccess>();

// =====================================================

// BACKGROUND SERVICES
// =====================================================
builder.Services.AddHostedService<TemporaryMemberSweeper>();
builder.Services.AddHostedService<ContactRequestSchemaCheck>();
builder.Services.AddHostedService<TaskExpiryService>();
builder.Services.AddHostedService<AttendanceSessionFinalizer>();
builder.Services.AddHostedService<TaskAssignmentTimeoutService>();
builder.Services.AddScoped<AttendanceService>();

// =====================================================

// DATABASE
// =====================================================
builder.Services.AddDbContext<TodoSmartAlertsContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection")
    )
);

// =====================================================
// JWT AUTHENTICATION
// =====================================================
var jwtKey = builder.Configuration["Jwt:Key"];
var jwtIssuer = builder.Configuration["Jwt:Issuer"];
var jwtAudience = builder.Configuration["Jwt:Audience"];

if (string.IsNullOrWhiteSpace(jwtKey))
{
    throw new InvalidOperationException(
        "JWT Key is missing from appsettings.json"
    );
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,

            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,

            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtKey)
            ),

            ClockSkew = TimeSpan.Zero
        };
    });

// =====================================================
// AUTHORIZATION
// =====================================================
builder.Services.AddAuthorization();

// =====================================================
// CORS
// =====================================================
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy
            .AllowAnyOrigin()
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// =====================================================

// RATE LIMITING
// =====================================================
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("authentication", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            success = false,
            message = "Too many attempts. Please wait a few minutes and try again."
        }, cancellationToken);
    };
});

// =====================================================

// SWAGGER
// =====================================================
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// =====================================================
// BUILD APP
// =====================================================
var app = builder.Build();

// =====================================================
// SWAGGER
// =====================================================
app.UseSwagger();

app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint(
        "/swagger/v1/swagger.json",
        "TODOLISTAPI v1"
    );

    options.RoutePrefix = "swagger";
});

// =====================================================

// MIDDLEWARE PIPELINE
// =====================================================
app.UseCors("AllowAll");
app.UseRateLimiter();
app.UseAuthentication();

// CORS
// =====================================================
app.UseCors("AllowAll");

// =====================================================
// AUTHENTICATION
// =====================================================
app.UseAuthentication();

// =====================================================
// AUTHORIZATION
// =====================================================

app.UseAuthorization();

// =====================================================
// CONTROLLERS
// =====================================================
app.MapControllers();

// =====================================================
// START API
// =====================================================
app.Run();











































//// ============================================================
//// Program.cs (TASK 4 FIXED + FILTERED version)
//// - Duplicate 'using TODOLISTAPI.Models;' removed.
//// - All old commented-out generations removed (they were below app.Run()).
//// - Active code is IDENTICAL to the verified building version.
//// ============================================================
//using Microsoft.AspNetCore.Authentication.JwtBearer;
//using Microsoft.EntityFrameworkCore;
//using Microsoft.IdentityModel.Tokens;
//using System.Text;

//using System.Threading.RateLimiting;
//using TODOLISTAPI.Models;
//using TODOLISTAPI.Services;



//var builder = WebApplication.CreateBuilder(args);

//// =====================================================
//// KESTREL - LISTEN ON ALL NETWORK INTERFACES
//// =====================================================

//// IMPORTANT:
//// 0.0.0.0 means the API accepts connections from:
//// localhost, LAN IP, phone, etc.

//builder.WebHost.UseUrls("http://0.0.0.0:5000");

//// =====================================================
//// CONTROLLERS
//// =====================================================
//builder.Services.AddControllers();
//builder.Services.AddScoped<GroupArrivalService>();
//builder.Services.AddScoped<TaskRecurrenceService>();
//builder.Services.AddScoped<TaskDependencyService>();

//// Task Attachments: file storage (validation + disk) and the single
//// place that decides who may upload / view / download / delete.
//builder.Services.AddScoped<TaskAttachmentStorage>();
//builder.Services.AddScoped<TaskAttachmentAccess>();

//// =====================================================

//// BACKGROUND SERVICES
//// =====================================================
//builder.Services.AddHostedService<TemporaryMemberSweeper>();
//builder.Services.AddHostedService<ContactRequestSchemaCheck>();

//// =====================================================

//// DATABASE
//// =====================================================
//builder.Services.AddDbContext<TodoSmartAlertsContext>(options =>
//    options.UseSqlServer(
//        builder.Configuration.GetConnectionString("DefaultConnection")
//    )
//);

//// =====================================================
//// JWT AUTHENTICATION
//// =====================================================
//var jwtKey = builder.Configuration["Jwt:Key"];
//var jwtIssuer = builder.Configuration["Jwt:Issuer"];
//var jwtAudience = builder.Configuration["Jwt:Audience"];

//if (string.IsNullOrWhiteSpace(jwtKey))
//{
//    throw new InvalidOperationException(
//        "JWT Key is missing from appsettings.json"
//    );
//}

//builder.Services
//    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//    .AddJwtBearer(options =>
//    {
//        options.TokenValidationParameters = new TokenValidationParameters
//        {
//            ValidateIssuer = true,
//            ValidateAudience = true,
//            ValidateLifetime = true,
//            ValidateIssuerSigningKey = true,

//            ValidIssuer = jwtIssuer,
//            ValidAudience = jwtAudience,

//            IssuerSigningKey = new SymmetricSecurityKey(
//                Encoding.UTF8.GetBytes(jwtKey)
//            ),

//            ClockSkew = TimeSpan.Zero
//        };
//    });

//// =====================================================
//// AUTHORIZATION
//// =====================================================
//builder.Services.AddAuthorization();

//// =====================================================
//// CORS
//// =====================================================
//builder.Services.AddCors(options =>
//{
//    options.AddPolicy("AllowAll", policy =>
//    {
//        policy
//            .AllowAnyOrigin()
//            .AllowAnyHeader()
//            .AllowAnyMethod();
//    });
//});

//// =====================================================

//// RATE LIMITING
//// =====================================================
//builder.Services.AddRateLimiter(options =>
//{
//    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

//    options.AddPolicy("authentication", httpContext =>
//        RateLimitPartition.GetFixedWindowLimiter(
//            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
//            factory: _ => new FixedWindowRateLimiterOptions
//            {
//                PermitLimit = 10,
//                Window = TimeSpan.FromMinutes(5),
//                QueueLimit = 0,
//                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
//            }));

//    options.OnRejected = async (context, cancellationToken) =>
//    {
//        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
//        await context.HttpContext.Response.WriteAsJsonAsync(new
//        {
//            success = false,
//            message = "Too many attempts. Please wait a few minutes and try again."
//        }, cancellationToken);
//    };
//});

//// =====================================================

//// SWAGGER
//// =====================================================
//builder.Services.AddEndpointsApiExplorer();
//builder.Services.AddSwaggerGen();

//// =====================================================
//// BUILD APP
//// =====================================================
//var app = builder.Build();

//// =====================================================
//// SWAGGER
//// =====================================================
//app.UseSwagger();

//app.UseSwaggerUI(options =>
//{
//    options.SwaggerEndpoint(
//        "/swagger/v1/swagger.json",
//        "TODOLISTAPI v1"
//    );

//    options.RoutePrefix = "swagger";
//});

//// =====================================================

//// MIDDLEWARE PIPELINE
//// =====================================================
//app.UseCors("AllowAll");
//app.UseRateLimiter();
//app.UseAuthentication();

//// CORS
//// =====================================================
//app.UseCors("AllowAll");

//// =====================================================
//// AUTHENTICATION
//// =====================================================
//app.UseAuthentication();

//// =====================================================
//// AUTHORIZATION
//// =====================================================

//app.UseAuthorization();

//// =====================================================
//// CONTROLLERS
//// =====================================================
//app.MapControllers();

//// =====================================================
//// START API
//// =====================================================
//app.Run();