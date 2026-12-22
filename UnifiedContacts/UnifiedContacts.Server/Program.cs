using Azure.Identity;
using Azure.Storage.Blobs;
using DbUp;
using DbUp.Engine;
using DbUp.Support;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.AspNetCore.Extensions;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnifiedContacts;
using UnifiedContacts.Engines;
using UnifiedContacts.Engines.SearchEngines;
using UnifiedContacts.Interfaces;
using UnifiedContacts.Models.Dto;
using UnifiedContacts.Models.Exceptions;
using UnifiedContacts.Repositories;
using UnifiedContacts.Settings;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

RuntimeInfoDto runtimeInfo = new RuntimeInfoDto();

if (builder.Environment.IsProduction())
{
    try
    {
        builder.Configuration.AddAzureKeyVault(
            new Uri($"https://{builder.Configuration["KeyVaultName"]}.vault.azure.net/"),
            new DefaultAzureCredential());
        runtimeInfo.KeyVaultConfigured = true;
    }
    catch (Exception e)
    {
        runtimeInfo.KeyVaultConfigured = false;
        runtimeInfo.KeyVaultErrorMessage = e.Message;
    }
}
else
{
    runtimeInfo.KeyVaultConfigured = true;
}

// Service setup
// Load settings
AuthSettings authSettings = new AuthSettings();
builder.Configuration.Bind("AuthSettings", authSettings);
AppSettings appSettings = new AppSettings();
builder.Configuration.GetSection("AppSettings").Bind(appSettings);
AppServiceSettings appServiceSettings = new AppServiceSettings();
builder.Configuration.Bind(appServiceSettings);

if (!string.IsNullOrWhiteSpace(authSettings.DatabaseConnectionString))
{
    using (SqlConnection connection = new SqlConnection(authSettings.DatabaseConnectionString))
    {
        try
        {
            connection.Open();
            connection.Close();
            runtimeInfo.DatabaseConfigured = true;
        }
        catch (Exception e)
        {
            runtimeInfo.DatabaseConfigured = false;
            runtimeInfo.DatabaseErrorMessage = e.Message;
        }
    }
}
else
{
    runtimeInfo.DatabaseConfigured = false;
}

//DbUp integration
if (runtimeInfo.DatabaseConfigured)
{
    UpgradeEngine upgrader = DeployChanges.To
        .SqlDatabase(authSettings.DatabaseConnectionString)
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.RunFirst."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 1 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._1._3._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 2 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._1._4._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 3 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._1._5._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 4 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._1._5._2."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 5 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._5._3._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 6 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._5._6._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 7 })
        .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), script => script.StartsWith("UnifiedContacts.Server.DatabaseScripts.Versions._5._7._0."), new SqlScriptOptions { ScriptType = ScriptType.RunOnce, RunGroupOrder = 8 })
        .Build();

    if (upgrader.IsUpgradeRequired())
    {
        try
        {
            DatabaseUpgradeResult dbResult = upgrader.PerformUpgrade();
            runtimeInfo.DbUpSuccessfull = dbResult.Successful;
            if (!dbResult.Successful)
            {
                runtimeInfo.DbUpErrorMessage = dbResult.Error.Message;
            }
        }
        catch (Exception e)
        {
            runtimeInfo.DbUpSuccessfull = false;
            runtimeInfo.DbUpErrorMessage = e.Message;
        }
    }
    else
    {
        runtimeInfo.DbUpSuccessfull = true;
    }
}

// Authentication
// Tenant binding of the teams scheme:
// A self hosted deployment serves exactly one tenant (AuthSettings.TenantId). Tokens of any other tenant are rejected, and if AuthSettings.TenantId is missing or invalid every token is rejected (fail closed).
// Only AppSettings.IsFreeSaaS == true is multi-tenant by design. Even then the issuer has to be the v2 issuer of the tenant named in the tid claim of the token.
bool isMultiTenantSaaS = appSettings.IsFreeSaaS == true; //IsFreeSaaS == null should be treated as false - hence the explicit '== true' is necessary
Guid? teamsTenantId = Guid.TryParse(authSettings.TenantId, out Guid parsedTeamsTenantId) && parsedTeamsTenantId != Guid.Empty ? parsedTeamsTenantId : (Guid?)null;
string? teamsValidIssuer = teamsTenantId == null ? null : $"https://login.microsoftonline.com/{teamsTenantId.Value:D}/v2.0";

// Returns the tenant id of an issuer in the exact v2 format https://login.microsoftonline.com/<tenantId>/v2.0 - null for everything else
Func<string?, Guid?> getTenantIdFromV2Issuer = (issuer) =>
{
    const string issuerPrefix = "https://login.microsoftonline.com/";
    const string issuerSuffix = "/v2.0";
    const int guidLength = 36;
    if (issuer == null
        || issuer.Length != issuerPrefix.Length + guidLength + issuerSuffix.Length
        || !issuer.StartsWith(issuerPrefix, StringComparison.Ordinal)
        || !issuer.EndsWith(issuerSuffix, StringComparison.Ordinal))
    {
        return null;
    }
    return Guid.TryParseExact(issuer.Substring(issuerPrefix.Length, guidLength), "D", out Guid issuerTenantId) && issuerTenantId != Guid.Empty ? issuerTenantId : (Guid?)null;
};

// Teams endpoints are only meant for delegated user tokens of the Teams app (scope access_as_user). App-only tokens and ID tokens with the same audience must not pass.
Func<ClaimsPrincipal?, bool> isDelegatedTeamsUser = (principal) =>
{
    if (principal == null)
    {
        return false;
    }
    if (principal.HasClaim(claim => claim.Type == "idtyp" && !string.Equals(claim.Value, "user", StringComparison.OrdinalIgnoreCase)))
    {
        return false;
    }
    if (!Guid.TryParse(principal.GetObjectId() ?? principal.FindFirst("oid")?.Value, out Guid userObjectId) || userObjectId == Guid.Empty)
    {
        return false;
    }
    return principal.Claims
        .Where(claim => claim.Type == "scp" || claim.Type == "http://schemas.microsoft.com/identity/claims/scope")
        .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Contains("access_as_user", StringComparer.Ordinal);
};

// Admin endpoints are only meant for delegated user tokens of the AdminPage app (scope AdminPage.ReadWrite.All) whose user holds the app role AdminPage.Admin on the AdminPage app registration.
// The audience alone does not make a caller an administrator: every account of the tenant can obtain a token for the AdminPage audience. App-only tokens (e.g. of the contacts API) never pass, as they carry no scope.
// A user without the role is rejected - the role is provisioned and assigned by Install-UnifiedContacts / Update-UnifiedContacts.
Func<ClaimsPrincipal?, bool> isAdminPageAdministrator = (principal) =>
{
    if (principal == null)
    {
        return false;
    }
    if (principal.HasClaim(claim => claim.Type == "idtyp" && !string.Equals(claim.Value, "user", StringComparison.OrdinalIgnoreCase)))
    {
        return false;
    }
    if (!Guid.TryParse(principal.GetObjectId() ?? principal.FindFirst("oid")?.Value, out Guid userObjectId) || userObjectId == Guid.Empty)
    {
        return false;
    }
    bool hasAdminPageScope = principal.Claims
        .Where(claim => claim.Type == "scp" || claim.Type == "http://schemas.microsoft.com/identity/claims/scope")
        .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Contains("AdminPage.ReadWrite.All", StringComparer.Ordinal);
    bool hasAdminRole = principal.Claims
        .Any(claim => (claim.Type == "roles" || claim.Type == ClaimTypes.Role) && string.Equals(claim.Value, "AdminPage.Admin", StringComparison.Ordinal));
    return hasAdminPageScope && hasAdminRole;
};

builder.Services.AddAuthentication(auth =>
{
    auth.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer("teams", options =>
{
    options.IncludeErrorDetails = false;
    options.Authority = $"https://login.microsoftonline.com/*";
    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters()
    {
        ValidateIssuer = true,
        IssuerValidator = (issuer, securityToken, validationParameters) =>
        {
            bool isValidIssuer = isMultiTenantSaaS
                ? getTenantIdFromV2Issuer(issuer) != null // Bound to the tid claim of the token in OnTokenValidated
                : teamsValidIssuer != null && string.Equals(issuer, teamsValidIssuer, StringComparison.Ordinal);
            if (!isValidIssuer)
            {
                throw new SecurityTokenInvalidIssuerException("Issuer is not valid") { InvalidIssuer = issuer };
            }
            return issuer;
        },
        ValidateAudience = true,
        ValidAudience = authSettings.ClientId,
    };

    options.Events = new JwtBearerEvents()
    {
        OnTokenValidated = (context) =>
        {
            // As we are expecting a v2 Token the issuer must follow: https://login.microsoftonline.com/<tentantId>/v2.0 and the tid claim has to name the same tenant
            Guid? issuerTenantId = getTenantIdFromV2Issuer(context.SecurityToken.Issuer);
            string? tokenTenantIdClaim = context.Principal?.GetObjectTenantId() ?? context.Principal?.FindFirst("tid")?.Value;
            if (issuerTenantId == null
                || !Guid.TryParse(tokenTenantIdClaim, out Guid tokenTenantId)
                || tokenTenantId != issuerTenantId.Value
                || (!isMultiTenantSaaS && (teamsTenantId == null || tokenTenantId != teamsTenantId.Value)))
            {
                context.Fail("Token tenant is not valid");
                return Task.CompletedTask;
            }

            if (!isDelegatedTeamsUser(context.Principal))
            {
                context.Fail("Token is not a delegated user token of the Teams app");
                return Task.CompletedTask;
            }

            return Task.CompletedTask;
        },

        OnAuthenticationFailed = (context) =>
        {
            context.Response.StatusCode = 401; //Necessery because otherwise 500 would be thrown in case of LifetimeValidation
            return Task.CompletedTask;
        }
    };
})
.AddJwtBearer("adminPage", options =>
{
    options.IncludeErrorDetails = false;
    options.Authority = $"https://login.microsoftonline.com/*";
    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters()
    {
        ValidateAudience = true,
        ValidAudience = $"api://{authSettings.AdminPageClientId}",
        ValidIssuer = $"https://sts.windows.net/{authSettings.AdminPageTenantId}/"
    };

    options.Events = new JwtBearerEvents()
    {
        OnTokenValidated = (context) =>
        {
            return Task.CompletedTask;
        },

        OnAuthenticationFailed = (context) =>
        {
            context.Response.StatusCode = 401; //Necessery because otherwise 500 would be thrown in case of LifetimeValidation
            return Task.CompletedTask;
        }
    };
}).AddPolicyScheme(
    JwtBearerDefaults.AuthenticationScheme,
    "Selector",
    options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            if (string.IsNullOrWhiteSpace(authSettings.AdminPageClientId) || string.IsNullOrWhiteSpace(authSettings.AdminPageTenantId) || string.IsNullOrWhiteSpace(authSettings.AdminPageClientSecret))
            {
                return "teams";
            }
            // Find the first authentication header with a JWT Bearer token whose issuer
            // contains one of the scheme names and return the found scheme name.
            string[] authHeaderNames = new[] {
                HeaderNames.Authorization,
                HeaderNames.WWWAuthenticate
            };
            StringValues headers = new StringValues();
            foreach (string? headerName in authHeaderNames)
            {
                if (context.Request.Headers.TryGetValue(headerName, out headers) && !StringValues.IsNullOrEmpty(headers))
                {
                    break;
                }
            }

            if (StringValues.IsNullOrEmpty(headers))
            {
                //Default to teams scheme
                return "teams";
            }

            foreach (string? header in headers)
            {
                if (!header.StartsWith(JwtBearerDefaults.AuthenticationScheme))
                {
                    continue;
                }
                string encodedToken = header.Substring(JwtBearerDefaults.AuthenticationScheme.Length + 1);
                JwtSecurityTokenHandler jwtHandler = new JwtSecurityTokenHandler();
                JwtSecurityToken decodedToken = jwtHandler.ReadJwtToken(encodedToken);
                IEnumerable<string>? audiences = decodedToken?.Audiences;
                if (UnifiedContacts.Extensions.IsNullOrEmpty(audiences))
                {
                    //Default to teams scheme
                    return "teams";
                }
                else
                {
                    string audience = audiences!.First().ToLower();
                    if (audience == $"api://{authSettings.AdminPageClientId!.ToLower()}")
                    {
                        return "adminPage";
                    }
                    else if (audience == authSettings.ClientId!.ToLower())
                    {
                        return "teams";
                    }
                }
            }
            //Default to main scheme
            return "teams";
        };
    });

builder.Services.AddAuthorization(options =>
{
    // Make sure AdminPage endpoints are authenticated thorugh AdminPage AppReg and the caller is an administrator
    options.AddPolicy("AdminPage", policy =>
    {
        policy.RequireAssertion(
            context =>
            {
                return authSettings.AdminPageClientId != null && context.User.HasClaim(claim => claim.Type == "aud" && claim.Value == $"api://{authSettings.AdminPageClientId}") && isAdminPageAdministrator(context.User);
            }
        );
    });

    options.AddPolicy("CustomerApi", policy =>
    {
        policy.RequireAssertion(
            context =>
            {
                return authSettings.AdminPageClientId != null && context.User.HasClaim(claim => claim.Type == "aud" && claim.Value == $"api://{authSettings.AdminPageClientId}");
            }
        );
    });

    // Make sure TeamsApp endpoints are authenticated thorugh TeamsApp AppReg
    options.AddPolicy("TeamsApp", policy =>
    {
        policy.RequireAssertion(
            context =>
            {
                return context.User.HasClaim(claim => claim.Type == "aud" && claim.Value == authSettings.ClientId) && isDelegatedTeamsUser(context.User);
            }
        );
    });
});

// Allow all cors in development
#if DEBUG
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: "AllowAllOrigin",
                      policy =>
                      {
                          policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
                      });
});

#endif

// Add services to the container.

// Setup Dependency injections
BlobServiceDto blobServiceClientDto = new BlobServiceDto();
if (!string.IsNullOrWhiteSpace(appSettings.BlobStorageUrl))
{
    try
    {
        BlobServiceClient blobServiceClient = new BlobServiceClient(
            new Uri($"https://{appSettings.BlobStorageUrl}"),
            new DefaultAzureCredential());
        blobServiceClientDto.Client = blobServiceClient;
    }
    catch (Exception)
    {
        //Fall through
    }
}

builder.Services.AddSingleton(blobServiceClientDto);
builder.Services.AddSingleton(appSettings);
builder.Services.AddSingleton(runtimeInfo);
builder.Services.AddSingleton(authSettings);
builder.Services.AddSingleton(appServiceSettings);
builder.Services.AddSingleton<UpdateStatusDto>();

//Engines
builder.Services.AddTransient<SBCLookupEngine>();
builder.Services.AddSingleton<SBCLookupAuthenticationEngine>();
builder.Services.AddSingleton<IGraphApiEngine, GraphApiEngine>();
builder.Services.AddSingleton<TelemetryEngine>();
builder.Services.AddSingleton<ContactManagementEngine>();
builder.Services.AddTransient<AdminControllerEngine>();

// Search Engines
builder.Services.AddSingleton<SearchEngineFactory>();
builder.Services.AddSingleton<AzureADSearchEngine>();
builder.Services.AddSingleton<UserContactsSearchEngine>();
builder.Services.AddSingleton<OrgContactsSearchEngine>();
builder.Services.AddSingleton<SharePointSearchEngine>();
builder.Services.AddSingleton<DatabaseSearchEngine>();

CacheRepository cacheRepository = new CacheRepository(authSettings, runtimeInfo);
try
{
    cacheRepository.SetValue("lastServerStartTimestamp", DateTime.UtcNow.ToString("O")).Forget();
}
catch (DatabaseNotConfiguredException)
{
    /* Fall through */
}
builder.Services.AddSingleton<CacheRepository>(cacheRepository);
builder.Services.AddSingleton<SettingsRepository>();
builder.Services.AddSingleton<UsageRepository>();
builder.Services.AddSingleton<FavoritesRepository>();
builder.Services.AddSingleton<DatabaseContactsRepository>();
builder.Services.AddTransient<TelemetryRepository>();

string? aiConnectionString = builder.Configuration.GetConnectionString("ApplicationInsights");
if (!string.IsNullOrWhiteSpace(aiConnectionString))
{
    ApplicationInsightsServiceOptions aiOptions = new ApplicationInsightsServiceOptions();
    aiOptions.ConnectionString = aiConnectionString;
    builder.Services.AddApplicationInsightsTelemetry(aiOptions); // This already injects the TelemetryClient
}
// Without a connection string no TelemetryClient is registered: a manually constructed v3 client throws NullReferenceException on Track* calls
builder.Services.AddHttpClient("default");

builder.Services.AddControllers().AddJsonOptions(options =>
{
    options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
}); ;
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Version = "v1",
        Title = "UnifiedContacts API",
        Description = "An ASP.NET Core Web API for searching contacts"
    });
    
    string xmlFilename = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, xmlFilename));
});

WebApplication app = builder.Build();

app.UseExceptionHandling();

app.UseDefaultFiles();
app.UseStaticFiles();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "UnifiedContacts API Docs");
        options.RoutePrefix = "api";
    });
    app.UseCors("AllowAllOrigin");
}


if (runtimeInfo.DatabaseConfigured)
{
    SettingsRepository? settingsRepository = app.Services.GetService<SettingsRepository>();
    if (settingsRepository != null)
    {
        await settingsRepository.UpdateRuntimeInfo();
    }
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.MapFallbackToFile("/index.html");

app.Run();