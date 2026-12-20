using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "8080"}");
var app = builder.Build();

var servers = new ConcurrentDictionary<string, Entry>();

app.MapPost("/publish", (Entry entry, HttpContext ctx) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    if (remote != null && remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
    if (remote != null && remote.AddressFamily == AddressFamily.InterNetwork && entry.port > 0)
        entry.code = Code($"{remote}:{entry.port}");
    if (string.IsNullOrWhiteSpace(entry.code)) return Results.BadRequest();
    entry.seen = DateTime.UtcNow;
    servers[entry.code] = entry;
    return Results.Ok();
});

app.MapGet("/list", () =>
{
    var cutoff = DateTime.UtcNow.AddSeconds(-30);
    foreach (var kv in servers)
        if (kv.Value.seen < cutoff) servers.TryRemove(kv.Key, out _);
    return Results.Json(servers.Values.OrderBy(s => s.players).Take(100).ToArray());
});

app.MapGet("/", () => "NIGHT-RUNNERS Online master server");

app.Run();

static string Code(string raw)
{
    const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    byte[] data = Encoding.ASCII.GetBytes(raw);
    var sb = new StringBuilder();
    int bits = 0, value = 0;
    foreach (byte b in data)
    {
        value = (value << 8) | b;
        bits += 8;
        while (bits >= 5)
        {
            sb.Append(alphabet[(value >> (bits - 5)) & 31]);
            bits -= 5;
        }
    }
    if (bits > 0) sb.Append(alphabet[(value << (5 - bits)) & 31]);
    return sb.ToString();
}

public class Entry
{
    public string code { get; set; }
    public string name { get; set; }
    public int players { get; set; }
    public bool password { get; set; }
    public int port { get; set; }
    public DateTime seen { get; set; }
}

