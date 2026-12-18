using DrishtiRemote.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddSingleton<RelayHub>();

var urls = Environment.GetEnvironmentVariable("DRISHTI_URLS")
           ?? builder.Configuration["urls"]
           ?? "http://0.0.0.0:47800";
builder.WebHost.UseUrls(urls);

var app = builder.Build();
app.MapRelayEndpoints();
app.Run();

public partial class Program;
