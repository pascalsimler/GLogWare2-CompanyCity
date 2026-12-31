using Gudel.GLogWare.Interfaces;
using Gudel.GLogWare.Logging;

namespace GantryManager;


public sealed class GantryHost : IHostedService, IAsyncDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<GantryHost> _logger;
    private readonly IMessageBus _messageBus;
    private readonly List<BridgeManager> _bridges = [];
    

    public GantryHost(
        IServiceProvider serviceProvider,
        IConfiguration configuration,
        ILogger<GantryHost> logger,
        IMessageBus messageBus)
    {
        _serviceProvider = serviceProvider;
        _configuration = configuration;
        _logger = logger;
        _messageBus = messageBus;

        CreateBridgeManagers();
    }

    private void CreateBridgeManagers()
    {
        foreach (var bridgeconfig in _configuration.GetSection($"GantryBridges").GetChildren())
        {
            var bridge = ActivatorUtilities.CreateInstance<BridgeManager>(_serviceProvider, bridgeconfig.Path);
            _bridges.Add(bridge);
            _logger.LogInformation("Bridge Instance for {bridge} created !", bridgeconfig.Path);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var subscriptionTopic = $"GantryBridges/+/Manager/Incoming";
        _messageBus.MessageBusNotification += OnMessageBusNotification;
        _messageBus.Init("GantryManager", [subscriptionTopic]);
        await _messageBus.StartAsync();

        foreach (var bridge in _bridges)
        {
            _logger.LogInformation($"{bridge}", bridge.BridgeId);
            await bridge.StartAsync(cancellationToken);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var bridge in _bridges)
        {
            await bridge.StopAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var bridge in _bridges)
        {
            await bridge.DisposeAsync();
        }
    }

    private async void OnMessageBusNotification(object? sender, MessageBusNotificationEventArgs e)
    {
        _logger.EnterMethod();
        _logger.LogKeyValue("e.NotificationType", e.NotificationType);

        switch (e.NotificationType)
        {
            case MessageBusNotificationType.Connected:
                _logger.LogInformation("Connected to message bus.");
                break;
            case MessageBusNotificationType.Disconnected:
                _logger.LogInformation("Disconnected from message bus.");
                break;
            case MessageBusNotificationType.MessageReceived:
                _logger.LogKeyValue("e.Topic", e.Topic);
                _logger.LogKeyValue("e.Payload", e.Payload);
                var parts = e.Topic.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var bridgeOP = parts.Length >= 3 ? parts[^3] : null;
                var bridge = _bridges.FirstOrDefault(b => string.Equals(b.BridgeId, bridgeOP, StringComparison.OrdinalIgnoreCase));
                if (bridge == null)
                {
                    _logger.LogError("Invalid bridge {bridge}", bridgeOP);
                }
                else
                {
                    bridge.OnMessageBusNotification(sender, e);
                }
                break;
        }

        _logger.LeaveMethod();
    }
}

