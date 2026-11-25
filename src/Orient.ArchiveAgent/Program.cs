using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orient.ArchiveAgent;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "OrientArchiveAgent");

builder.Services.AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.Section))
    .Validate(o => Uri.TryCreate(o.ServerBaseUrl, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps,
        "Agent:ServerBaseUrl must be an absolute https:// URL.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Agent:ApiKey is required.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.ArchiveRoot), "Agent:ArchiveRoot is required.")
    .ValidateOnStart();

builder.Services.AddHttpClient(ArchiveAgentWorker.HttpClientName, (sp, c) =>
{
    var o = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
    c.BaseAddress = new Uri(o.ServerBaseUrl.TrimEnd('/') + "/");
    c.DefaultRequestHeaders.Add("X-Archive-Agent-Key", o.ApiKey);
    c.Timeout = TimeSpan.FromMinutes(5);
});

builder.Services.AddHostedService<ArchiveAgentWorker>();

var host = builder.Build();
host.Run();
