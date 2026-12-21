using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Text;

using System.Threading.RateLimiting;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

using TODOLISTAPI.Models;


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
builder.Services.AddControllers();
builder.Services.AddScoped<GroupArrivalService>();
builder.Services.AddScoped<TaskRecurrenceService>();

// Task Attachments: file storage (validation + disk) and the single
// place that decides who may upload / view / download / delete.
builder.Services.AddScoped<TaskAttachmentStorage>();
builder.Services.AddScoped<TaskAttachmentAccess>();

// =====================================================

// BACKGROUND SERVICES
// =====================================================
builder.Services.AddHostedService<TemporaryMemberSweeper>();
builder.Services.AddHostedService<ContactRequestSchemaCheck>();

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


































































































//using Microsoft.AspNetCore.Authentication.JwtBearer;
//using Microsoft.EntityFrameworkCore;
//using Microsoft.IdentityModel.Tokens;
//using System.Text;
//using TODOLISTAPI.Models;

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















////var builder = WebApplication.CreateBuilder(args);

////// Add services to the container.

////builder.Services.AddControllers();
////// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
////builder.Services.AddOpenApi();

////var app = builder.Build();

////// Configure the HTTP request pipeline.
////if (app.Environment.IsDevelopment())
////{
////    app.MapOpenApi();
////}

////app.UseHttpsRedirection();

////app.UseAuthorization();

////app.MapControllers();

////app.Run();

//var builder = WebApplication.CreateBuilder(args);

//// Add services to the container.

//builder.Services.AddControllers();
//// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
//builder.Services.AddOpenApi();

//var app = builder.Build();

//// Configure the HTTP request pipeline.
//if (app.Environment.IsDevelopment())
//{
//    app.MapOpenApi();
//}

//app.UseHttpsRedirection();

//app.UseAuthorization();

//app.MapControllers();

//app.Run();


































//using Microsoft.AspNetCore.Authentication.JwtBearer;
//using Microsoft.EntityFrameworkCore;
//using Microsoft.IdentityModel.Tokens;
//using System.Text;

//using System.Threading.RateLimiting;
//using TODOLISTAPI.Models;
//using TODOLISTAPI.Services;

//using TODOLISTAPI.Models;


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


































































































////using Microsoft.AspNetCore.Authentication.JwtBearer;
////using Microsoft.EntityFrameworkCore;
////using Microsoft.IdentityModel.Tokens;
////using System.Text;
////using TODOLISTAPI.Models;

////var builder = WebApplication.CreateBuilder(args);

////// =====================================================
////// KESTREL - LISTEN ON ALL NETWORK INTERFACES
////// =====================================================
////// IMPORTANT:
////// 0.0.0.0 means the API accepts connections from:
////// localhost, LAN IP, phone, etc.
////builder.WebHost.UseUrls("http://0.0.0.0:5000");

////// =====================================================
////// CONTROLLERS
////// =====================================================
////builder.Services.AddControllers();

////// =====================================================
////// DATABASE
////// =====================================================
////builder.Services.AddDbContext<TodoSmartAlertsContext>(options =>
////    options.UseSqlServer(
////        builder.Configuration.GetConnectionString("DefaultConnection")
////    )
////);

////// =====================================================
////// JWT AUTHENTICATION
////// =====================================================
////var jwtKey = builder.Configuration["Jwt:Key"];
////var jwtIssuer = builder.Configuration["Jwt:Issuer"];
////var jwtAudience = builder.Configuration["Jwt:Audience"];

////if (string.IsNullOrWhiteSpace(jwtKey))
////{
////    throw new InvalidOperationException(
////        "JWT Key is missing from appsettings.json"
////    );
////}

////builder.Services
////    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
////    .AddJwtBearer(options =>
////    {
////        options.TokenValidationParameters = new TokenValidationParameters
////        {
////            ValidateIssuer = true,
////            ValidateAudience = true,
////            ValidateLifetime = true,
////            ValidateIssuerSigningKey = true,

////            ValidIssuer = jwtIssuer,
////            ValidAudience = jwtAudience,

////            IssuerSigningKey = new SymmetricSecurityKey(
////                Encoding.UTF8.GetBytes(jwtKey)
////            ),

////            ClockSkew = TimeSpan.Zero
////        };
////    });

////// =====================================================
////// AUTHORIZATION
////// =====================================================
////builder.Services.AddAuthorization();

////// =====================================================
////// CORS
////// =====================================================
////builder.Services.AddCors(options =>
////{
////    options.AddPolicy("AllowAll", policy =>
////    {
////        policy
////            .AllowAnyOrigin()
////            .AllowAnyHeader()
////            .AllowAnyMethod();
////    });
////});

////// =====================================================
////// SWAGGER
////// =====================================================
////builder.Services.AddEndpointsApiExplorer();
////builder.Services.AddSwaggerGen();

////// =====================================================
////// BUILD APP
////// =====================================================
////var app = builder.Build();

////// =====================================================
////// SWAGGER
////// =====================================================
////app.UseSwagger();

////app.UseSwaggerUI(options =>
////{
////    options.SwaggerEndpoint(
////        "/swagger/v1/swagger.json",
////        "TODOLISTAPI v1"
////    );

////    options.RoutePrefix = "swagger";
////});

////// =====================================================
////// CORS
////// =====================================================
////app.UseCors("AllowAll");

////// =====================================================
////// AUTHENTICATION
////// =====================================================
////app.UseAuthentication();

////// =====================================================
////// AUTHORIZATION
////// =====================================================
////app.UseAuthorization();

////// =====================================================
////// CONTROLLERS
////// =====================================================
////app.MapControllers();

////// =====================================================
////// START API
////// =====================================================
////app.Run();















//////var builder = WebApplication.CreateBuilder(args);

//////// Add services to the container.

//////builder.Services.AddControllers();
//////// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
//////builder.Services.AddOpenApi();

//////var app = builder.Build();

//////// Configure the HTTP request pipeline.
//////if (app.Environment.IsDevelopment())
//////{
//////    app.MapOpenApi();
//////}

//////app.UseHttpsRedirection();

//////app.UseAuthorization();

//////app.MapControllers();

//////app.Run();

////var builder = WebApplication.CreateBuilder(args);

////// Add services to the container.

////builder.Services.AddControllers();
////// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
////builder.Services.AddOpenApi();

////var app = builder.Build();

////// Configure the HTTP request pipeline.
////if (app.Environment.IsDevelopment())
////{
////    app.MapOpenApi();
////}

////app.UseHttpsRedirection();

////app.UseAuthorization();

////app.MapControllers();

////app.Run();

