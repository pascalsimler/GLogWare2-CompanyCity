using Gudel.GLogWare.Interfaces;
using Gudel.GLogWare.Logging;

namespace GantryManager;

public class BridgeManager : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BridgeManager> _logger;
    private readonly IMessageBus _messageBus;
    public readonly string BridgeId;
    private IDisposable? _logScope;

    public BridgeManager(
        string configPath,
        IConfiguration configuration,
        ILogger<BridgeManager> logger,
        IMessageBus messageBus)
    {
        _configPath = configPath;
        _configuration = configuration;
        _messageBus = messageBus;

        BridgeId = configPath.Split(":").Last();
        _logger = new PropertyLogger<BridgeManager>(logger, "BridgeId", BridgeId);
    }

    private void LoadConfiguration(string configPath)
    {
        _logger.LogKeyValue($"configPath", configPath);
        _logger.LogKeyValue($"BridgeId", BridgeId);
        _logger.LogKeyValue("_port", _configuration[$"{configPath}:Port"]);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        LoadConfiguration(_configPath);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
    }


    public async ValueTask DisposeAsync()
    {
    }

    public async void OnMessageBusNotification(object? sender, MessageBusNotificationEventArgs e)
    {
        _logger.EnterMethod();
        _logger.LogKeyValue("e.Topic", e.Topic);
        _logger.LogKeyValue("e.Payload", e.Payload);
        _logger.LeaveMethod();
    }
}
