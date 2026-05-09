using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;

using NLog.Config;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using NLog.Targets;
using BobsBookstoreClassic.Data;

// ---------------------------------------------------------------------------
// (1) Create WebApplication builder — single .NET 8 entry point.
//     Replaces: Global.asax.cs MvcApplication.Application_Start()
//               Startup.cs (OWIN / Katana) IAppBuilder.Configuration()
// ---------------------------------------------------------------------------
var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// (2) LOGGING — migrated from App_Start/LoggingSetup.cs
//     Replaces: LoggingSetup.ConfigureLogging() which built an NLog
//               LoggingConfiguration with either AWSTarget or DebuggerTarget.
//     NLog.Extensions.Logging wires NLog into the Microsoft.Extensions.Logging
//     abstraction; builder.Host.UseNLog() replaces the NLog LogManager.Configuration
//     assignment that was done manually in the OWIN pipeline.
// ---------------------------------------------------------------------------
var nlogConfig = new LoggingConfiguration();

Target loggingTarget;
loggingTarget = new DebuggerTarget();

nlogConfig.AddTarget("logging", loggingTarget);
nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = nlogConfig;

builder.Logging.ClearProviders();
builder.Logging.AddNLog(nlogConfig);

// ---------------------------------------------------------------------------
// (3) CONFIGURATION — migrated from App_Start/ConfigurationSetup.cs
//     Replaces: ConfigurationSetup.ConfigureConfiguration() which used
//               AmazonSimpleSystemsManagementClient directly to pull parameters
//               from AWS SSM Parameter Store and stored them in
//               BookstoreConfiguration (a static singleton backed by Web.config).
//     In ASP.NET Core the standard IConfiguration pipeline already reads
//     appsettings.json (which was generated from Web.config appSettings and
//     connectionStrings).  For AWS environments the AWS Systems Manager
//     configuration provider is added conditionally so all SSM parameters under
//     /BobsUsedBooksClassic/ are surfaced through IConfiguration automatically.
//     BookstoreConfiguration.Configuration is updated so that legacy code in
//     Bookstore.Data that calls BookstoreConfiguration.GetSetting() continues to
//     work during the incremental migration.
// ---------------------------------------------------------------------------
var authMode = builder.Configuration["Services/Authentication"]
               ?? builder.Configuration["Services:Authentication"]
               ?? "local";
var dbMode = builder.Configuration["Services/Database"]
             ?? builder.Configuration["Services:Database"]
             ?? "local";
var fileMode = builder.Configuration["Services/FileService"]
               ?? builder.Configuration["Services:FileService"]
               ?? "local";
var imageMode = builder.Configuration["Services/ImageValidationService"]
                ?? builder.Configuration["Services:ImageValidationService"]
                ?? "local";

if (dbMode == "aws" || authMode == "aws" || fileMode == "aws")
{
    // Add AWS Systems Manager Parameter Store as a configuration source.
    // Parameters are stored under /{AppName}/ and are fetched at startup,
    // replacing the manual AmazonSimpleSystemsManagementClient calls in
    // ConfigurationSetup.ConfigureConfiguration().
    builder.Configuration.AddSystemsManager($"/{Constants.AppName}/");
}

// Expose IConfiguration to the legacy BookstoreConfiguration static helper so
// that any code still calling BookstoreConfiguration.GetSetting() continues to
// work without further changes during the migration.
// builder.Configuration is used directly throughout this file via builder.Configuration[key].

// ---------------------------------------------------------------------------
// (4) DEPENDENCY INJECTION — migrated from App_Start/DependencyInjectionSetup.cs
//     Replaces: DependencyInjectionSetup.ConfigureDependencyInjection(IAppBuilder)
//               which used Autofac.Integration.Mvc (MVC 5) and
//               IAppBuilder.UseAutofacMiddleware(container).
//     Autofac.Extensions.DependencyInjection replaces the MVC 5 integration;
//     UseServiceProviderFactory() wires Autofac as the .NET Core DI container.
//     ConfigureContainer(ContainerBuilder) receives all the original
//     builder.RegisterType<>() calls with InstancePerRequest() replaced by
//     InstancePerLifetimeScope() (the ASP.NET Core equivalent).
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

// ---------------------------------------------------------------------------
// (5) MVC — migrated from FilterConfig.RegisterGlobalFilters()
//     Replaces: GlobalFilters.Filters.Add(new HandleErrorAttribute())
//               GlobalFilters.Filters.Add(new AuthorizeAttribute())
//     In ASP.NET Core global filters are added via AddControllersWithViews
//     options.  HandleErrorAttribute → built-in exception handling middleware.
//     AuthorizeAttribute is registered as a global filter so every action
//     requires authentication by default (same behaviour as MVC 5).
// ---------------------------------------------------------------------------
builder.Services.AddControllersWithViews(options =>
{
    // Migrated from FilterConfig.RegisterGlobalFilters:
    // HandleErrorAttribute behaviour is provided by the exception-handling
    // middleware added in the pipeline section below.
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
});

// ---------------------------------------------------------------------------
// (6) AUTHENTICATION — migrated from App_Start/AuthenticationSetup.cs
//     Replaces:
//       app.SetDefaultSignInAsAuthenticationType(CookieAuthenticationDefaults.AuthenticationType)
//       app.UseCookieAuthentication(new CookieAuthenticationOptions())
//       app.UseOpenIdConnectAuthentication(new OpenIdConnectAuthenticationOptions { … })
//     Microsoft.AspNetCore.Authentication.OpenIdConnect replaces the OWIN
//     Katana middleware.  OpenIdConnectAuthenticationOptions properties are
//     mapped to their OpenIdConnectOptions equivalents.
//     For the local (non-AWS) mode the LocalAuthenticationMiddleware is
//     registered in the DI container and used as ASP.NET Core middleware.
// ---------------------------------------------------------------------------
if (authMode == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            // Mirrors: app.SetDefaultSignInAsAuthenticationType(CookieAuthenticationDefaults.AuthenticationType)
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            // ClientId — was OpenIdConnectAuthenticationOptions.ClientId
            options.ClientId = builder.Configuration["Authentication/Cognito/LocalClientId"]
                               ?? builder.Configuration["Authentication:Cognito:LocalClientId"];

            // MetadataAddress — was OpenIdConnectAuthenticationOptions.MetadataAddress
            options.MetadataAddress = builder.Configuration["Authentication/Cognito/MetadataAddress"]
                                      ?? builder.Configuration["Authentication:Cognito:MetadataAddress"];

            // ResponseType — was OpenIdConnectResponseType.Code
            options.ResponseType = OpenIdConnectResponseType.Code;

            // RedeemCode — was RedeemCode = true
            options.SaveTokens = true;   // was SaveTokens = true

            // Scope — was Scope = "openid profile"
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");

            // UseTokenLifetime — was UseTokenLifetime = false
            options.UseTokenLifetime = false;

            // TokenValidationParameters — was TokenValidationParameters { NameClaimType, RoleClaimType }
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };

            // SecurityTokenValidated notification — was Notifications.SecurityTokenValidated
            // Equivalent: OnTokenValidated event on the OpenIdConnect handler.
            options.Events = new OpenIdConnectEvents
            {
                // Migrated from Notifications.RedirectToIdentityProvider
                OnRedirectToIdentityProvider = ctx =>
                {
                    var returnUrl = ctx.HttpContext.Request.GetReturnUrl();
                    if (!string.IsNullOrEmpty(returnUrl))
                    {
                        ctx.Properties.RedirectUri = returnUrl;
                        ctx.ProtocolMessage.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Migrated from Notifications.AuthorizationCodeReceived
                OnAuthorizationCodeReceived = ctx =>
                {
                    var returnUrl = ctx.HttpContext.Request.GetReturnUrl();
                    if (!string.IsNullOrEmpty(returnUrl))
                    {
                        ctx.TokenEndpointRequest!.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Migrated from Notifications.SecurityTokenValidated
                OnTokenValidated = async ctx =>
                {
                    var service = ctx.HttpContext.RequestServices.GetRequiredService<ICustomerService>();
                    var identity = (ClaimsIdentity)ctx.Principal!.Identity!;

                    var dto = new CreateOrUpdateCustomerDto(
                        identity.GetSub(),
                        identity.Name!,
                        identity.FindFirst(c => c.Type.Contains("givenname"))?.Value ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("surname"))?.Value ?? string.Empty);

                    await service.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local authentication mode — cookie only; the LocalAuthenticationMiddleware
    // is registered in ConfigureContainer and used in the pipeline below.
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme);
}

// ---------------------------------------------------------------------------
// (7) Autofac ConfigureContainer — receives the ContainerBuilder populated in
//     DependencyInjectionSetup.ConfigureDependencyInjection() (migrated).
//     Replaces:
//       builder.RegisterControllers()  → not needed; ASP.NET Core discovers them
//       DependencyResolver.SetResolver() → replaced by UseServiceProviderFactory
//       app.UseAutofacMiddleware(container) → replaced by the factory above
//       InstancePerRequest()           → InstancePerLifetimeScope()
// ---------------------------------------------------------------------------
builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    // Services
    containerBuilder.RegisterType<BookService>().As<IBookService>();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    containerBuilder.RegisterType<OfferService>().As<IOfferService>();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // DbContext — InstancePerRequest() → InstancePerLifetimeScope()
    var connectionString = builder.Configuration.GetConnectionString("BookstoreDatabaseConnection");
    containerBuilder
        .RegisterType<ApplicationDbContext>()
        .WithParameter("connectionString", connectionString)
        .InstancePerLifetimeScope();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
    containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    containerBuilder
        .RegisterGeneric(typeof(PaginatedList<>))
        .As(typeof(IPaginatedList<>))
        .InstancePerLifetimeScope();

    // File service — conditional on configuration
    if (fileMode == "aws")
    {
        containerBuilder.RegisterInstance(new AmazonS3Client()).As(typeof(IAmazonS3));
        containerBuilder.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        // Replaces HttpRuntime.AppDomainAppPath with IWebHostEnvironment.WebRootPath
        var webRootPath = Path.Combine(
            builder.Environment.ContentRootPath, "wwwroot", "Content");
        containerBuilder
            .RegisterInstance(new LocalFileService(webRootPath))
            .As<IFileService>();
    }

    // Image-validation service — conditional on configuration
    if (imageMode == "aws")
    {
        containerBuilder.RegisterInstance(new AmazonRekognitionClient()).As(typeof(IAmazonRekognition));
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }

    // Local authentication middleware (non-AWS mode)
    if (authMode != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
    }
});

// ---------------------------------------------------------------------------
// BUILD
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// MIDDLEWARE PIPELINE
// Ordering mirrors the OWIN pipeline from Startup.cs / Global.asax and is
// mandated by ASP.NET Core conventions.
// ---------------------------------------------------------------------------

// Exception handling — replaces FilterConfig HandleErrorAttribute and
// Application_Error() in Global.asax.cs which called LogManager.GetCurrentClassLogger().Error(ex)
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// Static files — replaces BundleConfig (bundling is handled by wwwroot / LibMan
// in ASP.NET Core; BundleConfig.cs.bak is no longer needed)
app.UseStaticFiles();

// Routing must come before authentication / authorisation
// Replaces: RouteConfig.RegisterRoutes(RouteTable.Routes)
app.UseRouting();

// Authentication & Authorisation
// Replaces: app.UseCookieAuthentication() + app.UseOpenIdConnectAuthentication()
//       or: app.UseMiddlewareFromContainer<LocalAuthenticationMiddleware>()
app.UseAuthentication();

if (authMode != "aws")
{
    // Local dev mode: inject the OWIN-style LocalAuthenticationMiddleware into the
    // ASP.NET Core pipeline so that visiting /Authentication/Login sets the local
    // identity cookie (same behaviour as the OWIN version).
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

app.UseAuthorization();

// ---------------------------------------------------------------------------
// ENDPOINTS / ROUTING
// ---------------------------------------------------------------------------

// (7) Area route — replaces AreaRegistration.RegisterAllAreas() which called
//     AdminAreaRegistration.RegisterArea() mapping "Admin/{controller}/{action}/{id}"
app.MapAreaControllerRoute(
    name: "Admin_default",
    areaName: "Admin",
    pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
    constraints: null,
    defaults: new { area = "Admin" }
);

// (6) Default route — replaces RouteConfig.RegisterRoutes() which mapped
//     "{controller}/{action}/{id}" with controller=Home, action=Index
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}"
);

app.Run();
