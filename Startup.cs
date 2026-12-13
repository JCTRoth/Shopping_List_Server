using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using ShoppingListServer.Database;
using ShoppingListServer.Exceptions;
using ShoppingListServer.Helpers;
using ShoppingListServer.Models;
using ShoppingListServer.Services;
using ShoppingListServer.LiveUpdates;
using ShoppingListServer.Services.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Npgsql;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;

namespace ShoppingListServer
{
    public class Startup
    {
        public Startup(IConfiguration configuration, IWebHostEnvironment env)
        {
            Configuration = configuration;
            Environment = env;
        }

        public IConfiguration Configuration { get; }
        public IWebHostEnvironment Environment { get; }

        public static ServiceProvider _serviceProvider;


        // This method gets called by the runtime. Use this method to add services to the container.
        // NOTE: ASP.NET Core requires either no parameters or a single IServiceCollection parameter.
        // The hosting environment is available through the Environment property injected into the constructor.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddCors();
            services.AddControllersWithViews();
            services.AddEndpointsApiExplorer();

            // Credential endpoints are the most attractive brute-force targets.
            // This is a per-instance/ip limiter; it is a speed bump, not a
            // replacement for a gateway/WAF limit in production.
            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddFixedWindowLimiter("auth", limiter =>
                {
                    limiter.PermitLimit = 30;
                    limiter.Window = TimeSpan.FromMinutes(1);
                    limiter.QueueLimit = 0;
                });
            });

            // Swagger / OpenAPI documentation, available at /swagger
            services.AddSwaggerGen(options =>
            {
                options.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = "ShoppingList API",
                    Version = "v1",
                    Description = "REST API of the ShoppingList / ShoppingNow server."
                });

                // Pick up the XML comments written in the controllers and models.
                // Wrapped in try/catch: a malformed doc comment must never break
                // the whole OpenAPI document.
                var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                if (File.Exists(xmlPath))
                {
                    try
                    {
                        options.IncludeXmlComments(xmlPath);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Warning: Could not read XML documentation for Swagger: " + ex.Message);
                    }
                }

                // JWT bearer authentication: allows "Authorize" in the Swagger UI.
                options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description = "Enter the JWT returned by POST /Users/authenticate."
                });
                options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                });
            });

            // configure strongly typed settings objects
            var appSettingsSection = Configuration.GetSection("AppSettings");
            services.Configure<AppSettings>(appSettingsSection);

            // configure jwt authentication
            var appSettings = appSettingsSection.Get<AppSettings>()
                ?? throw new InvalidOperationException("The AppSettings configuration section is missing.");
            ValidateJwtSecret(appSettings.Secret);
            var key = Encoding.UTF8.GetBytes(appSettings.Secret);
            services.AddAuthentication(x =>
            {
                x.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                x.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = false;
                options.SaveToken = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(key),
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    // Tokens are bearer credentials; accepting an expired one forever
                    // would make a leaked token impossible to revoke.
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(2)
                };

                // API Key AUTH.
                
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];

                        // If the request is on update hub
                        // TO DO get rout from config
                        var path = context.HttpContext.Request.Path;
                        if (!string.IsNullOrEmpty(accessToken) &&
                            (path.StartsWithSegments("/shoppingserver/update")))
                        {
                            // Read the token out of the query string
                            context.Token = accessToken;
                        }
                        return Task.CompletedTask;
                    }
                };

           });

            var signalRBuilder = services.AddSignalR();
            var redisConnectionString = Configuration.GetConnectionString("Redis");
            if (!string.IsNullOrWhiteSpace(redisConnectionString))
            {
                signalRBuilder.AddStackExchangeRedis(redisConnectionString);
            }

            // configure DI for application services
            // Scoped services are created once per request.
            services.AddScoped<IUserService, UserService>();
            services.AddScoped<IRestService, RestService>();
            services.AddScoped<IEMailVerificationService, EMailVerificationService>();
            services.AddScoped<IResetPasswordService, ResetPasswordService>();
            services.AddScoped<IShoppingService, ShoppingService>();
            // Transient services are created each time they are requested.
            services.AddTransient<IUserHub, UserHubService>();
            services.AddTransient<IShoppingHub, ShoppingHubService>();
            services.AddTransient<IPushNotificationService, PushNotificationService>();
            services.AddTransient<IAuthenticationService, AuthenticationService>();

            //_serviceProvider = services.BuildServiceProvider();


            // PostgreSQL database
            // Npgsql.EntityFrameworkCore.PostgreSQL: https://www.npgsql.org/efcore/
            // A PostgreSQL database must be setup in the system with a name and user access specified in appsettings.json
            // Accept any casing of true/false (bool.TryParse); anything unparsable keeps the
            // previous default of using the Docker host. A plain == "False" comparison
            // silently treated lowercase "false" as Docker.
            bool useDocker = !bool.TryParse(appSettings.UseDocker, out bool parsedUseDocker) || parsedUseDocker;
            string dbServerAddress = useDocker ? appSettings.DbServerAddressDocker : appSettings.DbServerAddress;

            // Build the connection string with the strongly typed builder so that
            // values containing semicolons or special characters are escaped.
            var connectionStringBuilder = new NpgsqlConnectionStringBuilder(dbServerAddress)
            {
                Username = appSettings.DbUser,
                Password = appSettings.DbPassword,
                Database = appSettings.DbName,
            };
            string connectionString = connectionStringBuilder.ConnectionString;

            // Console.WriteLine("Database connection string = " + connectionString);

            services.AddDbContextPool<AppDb>(
                options => {
                    options.UseLazyLoadingProxies();
                    bool useSQLite = Configuration.GetValue<bool>("UseSQLite");
                    if (useSQLite)
                    {
                        options.UseSqlite("Data Source=shoppinglist.db");
                    }
                    else
                    {
                        options.UseNpgsql(
                            connectionString,
                            npgsqlOptions =>
                            {
                                // The API starts before PostgreSQL is necessarily
                                // accepting connections; retry instead of crashing.
                                npgsqlOptions.EnableRetryOnFailure(5, TimeSpan.FromSeconds(5), null);
                            });
                    }
#if DEBUG
                    options.EnableDetailedErrors();
#endif
  
                    // Enable sensitive-data logging only when explicitly enabled in configuration.
                    var enableSensitiveLogging = Configuration.GetValue<bool>("AppSettings:EnableSensitiveDataLogging", false);
                    if (Environment.IsDevelopment() && enableSensitiveLogging)
                    {
                        options.EnableSensitiveDataLogging();
                    }
                });

            Console.WriteLine("Network adapter prioritization:");
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus == OperationalStatus.Up)
                {
                    Console.WriteLine(ni.NetworkInterfaceType.ToString());
                }
            }
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            // Behind the Kubernetes ingress the direct peer is Traefik, so the
            // rate limiter must see the forwarded client address. This is opt-in
            // because a directly exposed API must not trust spoofed headers.
            if (Configuration.GetValue<bool>("UseForwardedHeaders"))
            {
                var forwardedHeaders = new ForwardedHeadersOptions
                {
                    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
                };
                forwardedHeaders.KnownNetworks.Clear();
                forwardedHeaders.KnownProxies.Clear();
                app.UseForwardedHeaders(forwardedHeaders);
            }

            // Map expected client errors to useful status codes and never leak
            // internal exception details (database messages, paths, stack traces).
            app.UseExceptionHandler(c => c.Run(async context =>
            {
                var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;

                (int StatusCode, string Message) response = exception switch
                {
                    BadRequestException badRequest when badRequest.ClientMessage == StatusMessages.UserNotFound
                        => (StatusCodes.Status404NotFound, StatusMessages.UserNotFound),
                    BadRequestException badRequest when badRequest.ClientMessage == StatusMessages.ListNotFound
                        => (StatusCodes.Status404NotFound, StatusMessages.ListNotFound),
                    BadRequestException badRequest => (StatusCodes.Status400BadRequest, badRequest.ClientMessage),
                    EMailIInvalidException => (StatusCodes.Status400BadRequest, StatusMessages.EMailInvalid),
                    EMailInUseException => (StatusCodes.Status409Conflict, StatusMessages.EMailInUse),
                    PasswordIncorrectException => (StatusCodes.Status401Unauthorized, StatusMessages.PasswordIncorrect),
                    AccountAuthenticationFailedException => (StatusCodes.Status401Unauthorized, StatusMessages.AccountAuthenticationFailed),
                    UserNotFoundException => (StatusCodes.Status404NotFound, StatusMessages.UserNotFound),
                    ShoppingListNotFoundException => (StatusCodes.Status404NotFound, StatusMessages.ListNotFound),
                    NoShoppingListPermissionException => (StatusCodes.Status403Forbidden, StatusMessages.MissingListPermission),
                    ResetPasswordCodeMissingException => (StatusCodes.Status400BadRequest, StatusMessages.PasswordResetCodeMissing),
                    ArgumentException => (StatusCodes.Status400BadRequest, StatusMessages.InvalidRequest),
                    BadHttpRequestException badHttpRequest => (badHttpRequest.StatusCode, StatusMessages.InvalidRequest),
                    _ => (StatusCodes.Status500InternalServerError, StatusMessages.SomethingWentWrong)
                };

                if (response.StatusCode >= 500)
                {
                    context.RequestServices
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("GlobalExceptionHandler")
                        .LogError(exception, "Unhandled exception while processing {Method} {Path}",
                            context.Request.Method, context.Request.Path);
                }

                context.Response.StatusCode = response.StatusCode;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new { message = response.Message });
            }));

            // Handle all other non cached exceptions
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(Unhandled_Exceptions);

            // global cors policy
            app.UseCors(x => x
                .AllowAnyOrigin()
                .AllowAnyMethod()
                .AllowAnyHeader());

            app.UseRouting();
            app.UseRateLimiter();

            // Swagger UI:            /swagger
            // OpenAPI document:      /swagger/v1/swagger.json
            app.UseSwagger();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/swagger/v1/swagger.json", "ShoppingList API v1");
                options.RoutePrefix = "swagger";
                options.DocExpansion(Swashbuckle.AspNetCore.SwaggerUI.DocExpansion.None);
            });

            app.UseAuthentication();
            app.UseAuthorization();

            // Server accessibility on browser routes
            // Define new StaticFileOptions to enable access of files with no ending (apple-app-site-association)
            app.UseStaticFiles(new StaticFileOptions
            {
                ServeUnknownFileTypes = true,
                DefaultContentType = "text/plain"
            });

            var appSettingsSection = Configuration.GetSection("AppSettings");
            var appSettings = appSettingsSection.Get<AppSettings>();
            if (bool.TryParse(appSettings.UseHttpsRedirect, out bool useHttpsRedirect) && useHttpsRedirect)
                app.UseHttpsRedirection();
#if DEBUG
            // This overwrites the exception handler from the call app.UseExceptionHandler() above.
            //app.UseDeveloperExceptionPage();
            app.UseHsts();
#else
            app.UseHsts();
#endif

            try
            {
                bool useFirebase = Configuration.GetValue<bool>("UseFirebase");
                if (useFirebase)
                {
                    FirebaseApp.Create(new AppOptions()
                    {
                        Credential = GoogleCredential.GetApplicationDefault(),
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: Failed to initialize Firebase.\n" + ex.StackTrace);
            }
            


            // SignalR/Websockets
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapHub<UpdateHub_Controller>("/shoppingserver/update");
                endpoints.MapControllers();
            });

            Console.WriteLine("Apply Database Migrations.");
            // apply migrations
            using (var serviceScope = app.ApplicationServices.GetService<IServiceScopeFactory>().CreateScope())
            {
                var context = serviceScope.ServiceProvider.GetRequiredService<AppDb>();

                if (context.Database.IsNpgsql())
                {
                    // The deployment can roll several pods at once; serialize the startup migration
                    // with a PostgreSQL advisory lock so they cannot race on the history table.
                    context.Database.OpenConnection();
                    try
                    {
                        context.Database.ExecuteSqlRaw("SELECT pg_advisory_lock(918273645)");
                        context.Database.Migrate();
                    }
                    finally
                    {
                        context.Database.ExecuteSqlRaw("SELECT pg_advisory_unlock(918273645)");
                        context.Database.CloseConnection();
                    }
                }
                else if (context.Database.IsSqlite())
                {
                    // SQLite is the local/test provider. The migrations are authored for
                    // PostgreSQL, so build the local schema directly from the current model
                    // instead of comparing it against the PostgreSQL migration snapshot.
                    context.Database.EnsureCreated();
                }
                else
                {
                    context.Database.Migrate();
                }

            }
        }

        private void Unhandled_Exceptions(object sender, UnhandledExceptionEventArgs e)
        {
            // Console.WriteLine("Unhandled Exception:" + (e.ExceptionObject as Exception).Message);
        }

        /// <summary>
        /// HS256 needs at least 256 bits of key material. Also reject the checked-in
        /// placeholder so a deployment cannot accidentally sign tokens with it.
        /// </summary>
        private static void ValidateJwtSecret(string secret)
        {
            if (string.IsNullOrWhiteSpace(secret)
                || secret.StartsWith("REPLACE_", StringComparison.Ordinal)
                || Encoding.UTF8.GetByteCount(secret) < 32)
            {
                throw new InvalidOperationException(
                    "AppSettings:Secret must be a random value of at least 32 bytes and must not be a placeholder.");
            }
        }
    }
}
