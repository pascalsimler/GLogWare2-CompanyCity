using System.Data;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gudel.GLogWare.Infrastructure;
using Gudel.GLogWare.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GLogWareWebApp.Services;

public sealed record ShirkaOrder(Guid Id, string Topic, string Payload, string Reason);

public sealed record ShirkaReply(string Text, IReadOnlyList<ShirkaOrder> Orders);

/// <summary>Singleton owning the MQTT connection used by Shirka to send orders to the PLCs.</summary>
public sealed class ShirkaMqttPublisher(IMessageBus bus)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _started;

    public async Task PublishAsync(string topic, string payload)
    {
        await _lock.WaitAsync();
        try
        {
            if (!_started)
            {
                bus.Init("GLogWareWebApp-Shirka", []);
                await bus.StartAsync();
                _started = true;
            }
        }
        finally
        {
            _lock.Release();
        }
        await bus.PublishAsync(topic, payload);
    }
}

/// <summary>
/// Shirka, the on-board computer: answers operator questions with an OpenAI-compatible chat model
/// that can query the GLogWare database (read-only) and propose MQTT orders (confirmed by the operator).
/// </summary>
public sealed partial class ShirkaService(
    IConfiguration configuration,
    GLogWareDbContext db,
    ShirkaMqttPublisher publisher,
    IHttpClientFactory httpClientFactory,
    ILogger<ShirkaService> logger)
{
    private const int MaxRows = 100;
    private const int MaxToolRounds = 6;

    private readonly List<JsonNode> _history = [];
    private readonly Dictionary<Guid, ShirkaOrder> _pending = [];

    private string? Token => configuration["Shirka:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Token) || !string.IsNullOrWhiteSpace(configuration["Shirka:Endpoint"]);

    public async Task<ShirkaReply> AskAsync(string question, CancellationToken ct = default)
    {
        var orders = new List<ShirkaOrder>();
        _history.Add(new JsonObject { ["role"] = "user", ["content"] = question });
        TrimHistory();

        for (int round = 0; round < MaxToolRounds; round++)
        {
            var message = await CallModelAsync(ct);
            _history.Add(message.DeepClone());

            var toolCalls = message["tool_calls"]?.AsArray();
            if (toolCalls is null || toolCalls.Count == 0)
            {
                return new ShirkaReply(message["content"]?.GetValue<string>() ?? string.Empty, orders);
            }

            foreach (var call in toolCalls)
            {
                string result = await ExecuteToolAsync(
                    call!["function"]!["name"]!.GetValue<string>(),
                    call["function"]!["arguments"]?.GetValue<string>() ?? "{}",
                    orders,
                    ct);
                _history.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = call["id"]!.GetValue<string>(),
                    ["content"] = result
                });
            }
        }

        return new ShirkaReply("Je n'ai pas rÃ©ussi Ã  conclure ma rÃ©flexion. Pouvez-vous reformuler ?", orders);
    }

    public async Task ConfirmOrderAsync(Guid id)
    {
        if (!_pending.Remove(id, out var order)) return;
        logger.LogInformation("Shirka order confirmed: {Topic} {Payload}", order.Topic, order.Payload);
        await publisher.PublishAsync(order.Topic, order.Payload);
    }

    public void CancelOrder(Guid id) => _pending.Remove(id);

    public void Reset()
    {
        _history.Clear();
        _pending.Clear();
    }

    private void TrimHistory()
    {
        // Keep the context bounded, always starting on a user message so tool-call pairs stay intact.
        while (_history.Count > 30)
        {
            _history.RemoveAt(0);
            while (_history.Count > 0 && _history[0]["role"]?.GetValue<string>() != "user") _history.RemoveAt(0);
        }
    }

    private async Task<JsonNode> CallModelAsync(CancellationToken ct)
    {
        string endpoint = (configuration["Shirka:Endpoint"] ?? "https://api.openai.com/v1").TrimEnd('/');
        string model = configuration["Shirka:Model"] ?? "gpt-4o-mini";

        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = BuildSystemPrompt() } };
        foreach (var m in _history) messages.Add(m.DeepClone());

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["tools"] = BuildTools()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(Token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        var http = httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(90);
        using var response = await http.SendAsync(request, ct);
        string json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogError("Shirka model call failed: {Status} {Body}", response.StatusCode, json);
            throw new InvalidOperationException($"Model call failed ({(int)response.StatusCode}).");
        }

        if (!json.TrimStart().StartsWith('{'))
        {
            logger.LogError("Shirka model endpoint returned a non-JSON body: {Body}", json);
            throw new InvalidOperationException(
                $"Unexpected response from {endpoint} (\"{json.Trim()[..Math.Min(80, json.Trim().Length)]}\"). Check the endpoint and network/proxy.");
        }

        return JsonNode.Parse(json)!["choices"]![0]!["message"]!;
    }

    private string BuildSystemPrompt()
    {
        string root = configuration["MQTTBroker:RootTopic"] ?? string.Empty;
        string prefixes = string.Join(", ", AllowedTopicPrefixes());
        return $"""
            Tu es Shirka, l'ordinateur de bord de GLogWare (comme Shirka dans Ulysse 31), un systÃ¨me de logistique
            avec convoyeurs, ponts de portiques et stockage de pneus. Tu rÃ©ponds en franÃ§ais, de faÃ§on brÃ¨ve et claire,
            en phrases simples adaptÃ©es Ã  la lecture Ã  voix haute (pas de markdown, pas de tableaux).
            Pour toute question sur l'Ã©tat du systÃ¨me, interroge la base avec l'outil query_database (SELECT uniquement)
            plutÃ´t que de deviner. Pour agir sur les automates, utilise propose_mqtt_order : l'opÃ©rateur devra confirmer
            l'ordre avant envoi, ne prÃ©tends donc jamais qu'il a dÃ©jÃ  Ã©tÃ© exÃ©cutÃ©. Les topics autorisÃ©s commencent par :
            {prefixes} (le prÃ©fixe racine {root}/ est ajoutÃ© automatiquement). Si tu ne connais pas le topic ou le
            format du message exact, demande Ã  l'opÃ©rateur plutÃ´t que d'inventer.

            SchÃ©ma de la base :
            {BuildSchema()}
            """;
    }

    private string BuildSchema()
    {
        var sb = new StringBuilder();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null))
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            var columns = entity.GetProperties()
                .Select(p => p.GetColumnName(table))
                .Where(c => c is not null);
            string schema = entity.GetSchema() is { Length: > 0 } s ? $"{s}." : string.Empty;
            sb.AppendLine($"- {schema}{entity.GetTableName()}({string.Join(", ", columns)})");
        }
        return sb.ToString();
    }

    private static JsonArray BuildTools() => JsonNode.Parse("""
        [
          {"type":"function","function":{"name":"query_database",
            "description":"Execute a single read-only SQL SELECT statement on the GLogWare database and return up to 100 rows as JSON.",
            "parameters":{"type":"object","properties":{"sql":{"type":"string"}},"required":["sql"]}}},
          {"type":"function","function":{"name":"propose_mqtt_order",
            "description":"Propose an MQTT order to send to a PLC service. It is only sent after the operator confirms.",
            "parameters":{"type":"object","properties":{
              "topic":{"type":"string","description":"Topic relative to the root topic"},
              "payload":{"type":"string","description":"Message payload"},
              "reason":{"type":"string","description":"Short human readable description of the order"}},
              "required":["topic","payload","reason"]}}}
        ]
        """)!.AsArray();

    private string[] AllowedTopicPrefixes() =>
        configuration["Shirka:AllowedTopicPrefixes"]?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        ?? ["Conveyors/", "Bridges/", "Gantries/"];

    private async Task<string> ExecuteToolAsync(string name, string arguments, List<ShirkaOrder> orders, CancellationToken ct)
    {
        try
        {
            var args = JsonNode.Parse(arguments)!;
            switch (name)
            {
                case "query_database":
                    return await QueryAsync(args["sql"]!.GetValue<string>(), ct);

                case "propose_mqtt_order":
                    string topic = args["topic"]!.GetValue<string>().Trim().TrimStart('/');
                    if (topic.Contains('+') || topic.Contains('#') || topic.Contains("..")
                        || !AllowedTopicPrefixes().Any(p => topic.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        return $"Error: topic not allowed. Allowed prefixes: {string.Join(", ", AllowedTopicPrefixes())}";
                    }
                    var order = new ShirkaOrder(Guid.NewGuid(), topic, args["payload"]!.GetValue<string>(), args["reason"]!.GetValue<string>());
                    _pending[order.Id] = order;
                    orders.Add(order);
                    return "Order queued, waiting for operator confirmation.";

                default:
                    return $"Error: unknown tool {name}.";
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Shirka tool {Tool} failed", name);
            return $"Error: {ex.Message}";
        }
    }

    private async Task<string> QueryAsync(string sql, CancellationToken ct)
    {
        sql = sql.Trim().TrimEnd(';').Trim();
        if (!SelectOnly().IsMatch(sql) || sql.Contains(';') || sql.Contains("--") || sql.Contains("/*") || Forbidden().IsMatch(sql))
        {
            return "Error: only a single read-only SELECT statement is allowed.";
        }

        var connection = db.Database.GetDbConnection();
        bool opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync(ct);
        try
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 15;
            await using var reader = await command.ExecuteReaderAsync(ct);

            var rows = new JsonArray();
            while (rows.Count < MaxRows && await reader.ReadAsync(ct))
            {
                var row = new JsonObject();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : JsonValue.Create(Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture));
                }
                rows.Add(row);
            }
            return rows.ToJsonString();
        }
        finally
        {
            if (opened) await connection.CloseAsync();
        }
    }

    [GeneratedRegex(@"^\s*(select|with)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelectOnly();

    [GeneratedRegex(@"\b(insert|update|delete|drop|alter|create|truncate|merge|exec|execute|grant|revoke|into|xp_\w*|sp_\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();
}



