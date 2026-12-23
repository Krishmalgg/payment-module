using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using PaymentMessaging.Security;
using System.Security.Cryptography;

namespace PaymentModule.Infrastructure.Communication.Core.Connection;

/// <summary>
/// Manages a persistent TCP connection to RabbitMQ.
/// Connections are long-lived and heavy; Channels are lightweight.
/// </summary>
public class RabbitMqConnection : IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<RabbitMqConnection> _logger;
    private IConnection? _connection;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _disposed;

    public RabbitMqConnection(IConfiguration configuration, ILogger<RabbitMqConnection> logger)
    {
        _configuration = configuration;
        _logger = logger;
        const string section = "Messaging:RabbitMq:";
        var sendKey = RabbitMqMessageAuthentication.ReadKey(configuration[section + "PaymentToMainKey"], section + "PaymentToMainKey");
        var receiveKey = RabbitMqMessageAuthentication.ReadKey(configuration[section + "MainToPaymentKey"], section + "MainToPaymentKey");
        if (CryptographicOperations.FixedTimeEquals(sendKey, receiveKey))
            throw new InvalidOperationException("Configure a different RabbitMQ signing key for each direction.");
    }

    public async Task<IConnection> GetConnectionAsync(CancellationToken ct = default)
    {
        if (_connection != null && _connection.IsOpen)
        {
            return _connection;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_connection != null && _connection.IsOpen)
            {
                return _connection;
            }

            _logger.LogInformation("Creating new RabbitMQ connection...");

            const string section = "Messaging:RabbitMq:";
            var host = _configuration[section + "Host"] ?? "localhost";
            var factory = new ConnectionFactory
            {
                HostName = host,
                UserName = _configuration[section + "Username"] ?? "guest",
                Password = _configuration[section + "Password"] ?? "guest",
                Port = int.TryParse(_configuration[section + "Port"], out var port) ? port : 5671,
                VirtualHost = _configuration[section + "VirtualHost"] ?? "/",
                Ssl = new SslOption { Enabled = true, ServerName = host }
            };

            _connection = await factory.CreateConnectionAsync(ct);
            _logger.LogInformation("RabbitMQ connection established.");

            return _connection;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to RabbitMQ");
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        
        // In v7.0 connection is IAsyncDisposable, but we implement basic Dispose pattern for DI
        // Ideally we should call DisposeAsync()
        _connection?.Dispose();
        _lock.Dispose();
        _disposed = true;
    }
}
