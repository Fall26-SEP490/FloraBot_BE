using DotNetCore.CAP;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FloraBot.Api.Tests;

internal static class CapConsumerReadiness
{
    public static async Task WaitAsync(IServiceProvider services)
    {
        var rabbit = services.GetRequiredService<IOptions<RabbitMQOptions>>().Value;
        var cap = services.GetRequiredService<IOptions<CapOptions>>().Value;
        var queue = $"{cap.DefaultGroupName}.{cap.Version}";
        var factory = new ConnectionFactory
        {
            HostName = rabbit.HostName,
            Port = rabbit.Port,
            UserName = rabbit.UserName,
            Password = rabbit.Password,
            VirtualHost = rabbit.VirtualHost,
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var connection = await factory.CreateConnectionAsync(ct);
        while (true)
        {
            // A missing queue closes the channel, so each passive check gets a new channel.
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            try
            {
                var state = await channel.QueueDeclarePassiveAsync(queue, ct);
                if (state.ConsumerCount > 0) return;
            }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
            {
                // CAP is still declaring and binding the isolated test queue.
            }

            await Task.Delay(100, ct);
        }
    }
}
