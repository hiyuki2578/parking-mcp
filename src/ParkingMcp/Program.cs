using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ParkingMcp;

var builder = Host.CreateApplicationBuilder(args);

// stdio transport では stdout が JSON-RPC 専用なので、ログはすべて stderr に出す
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services
    .AddHttpClient(Web.HttpClientName, http =>
    {
        http.Timeout = TimeSpan.FromSeconds(25);
        // 個人用の非公式ツールであることが分かる名前にする（連絡先などの個人情報は入れない）
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "parking-mcp/0.1 (personal, non-commercial)");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ja");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    });

builder.Services.AddSingleton<Web>();
builder.Services.AddSingleton<Geocoder>();
builder.Services.AddSingleton<TimesClient>();
builder.Services.AddSingleton<ReparkClient>();
builder.Services.AddSingleton<OsmClient>();

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly(serializerOptions: new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        // 日本語を \uXXXX にエスケープするとトークンを無駄に消費するのでそのまま出す
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    });

await builder.Build().RunAsync();
