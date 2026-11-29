using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Sms.Domain.Messages;
using Sms.Infrastructure.Persistence;
using Sms.Infrastructure.Security;

namespace Sms.Infrastructure.Tests;

[Collection(PostgresTestCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SmsMessageConcurrencySqlTests
{
    [PostgresFact]
    public async Task ConcurrentClaimsAndScheduling_AllowOnlyOneWinner()
    {
        var connectionString = Environment.GetEnvironmentVariable("SMS_TEST_POSTGRES")!;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["Encryption:MasterKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }).Build();
        var repository = new SmsMessageRepository(new SqlConnectionFactory(configuration), new AesGcmSmsContentProtector(configuration));
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        try
        {
            await connection.ExecuteAsync("INSERT INTO Tenants(Id, Name, IsActive, CreatedAt) VALUES (@Tenant, 'Concurrency test', TRUE, CURRENT_TIMESTAMP), (@Other, 'Other concurrency test', TRUE, CURRENT_TIMESTAMP);", new { Tenant = tenant, Other = other });
            var queued = Message(SmsQueueStatus.Queued, null);
            var due = Message(SmsQueueStatus.Scheduled, now.AddMinutes(-1));
            var future = Message(SmsQueueStatus.Scheduled, now.AddMinutes(1));
            foreach (var message in new[] { queued, due, future })
                await repository.InsertAsync(message);

            Assert.False(await repository.TryClaimQueuedAsync(other, queued.Id, now));
            Assert.False(await repository.TryQueueScheduledAsync(other, due.Id, now));
            Assert.False(await repository.TryQueueScheduledAsync(tenant, future.Id, now));
            Assert.False(await repository.TryClaimQueuedAsync(tenant, due.Id, now));

            var scheduled = await Task.WhenAll(Enumerable.Range(0, 16)
                .Select(_ => repository.TryQueueScheduledAsync(tenant, due.Id, now)));
            Assert.Single(scheduled.Where(x => x));
            Assert.Equal(SmsQueueStatus.Queued, (await repository.GetByIdAsync(tenant, due.Id))!.QueueStatus);

            foreach (var message in new[] { queued, due })
            {
                var claims = await Task.WhenAll(Enumerable.Range(0, 16)
                    .Select(_ => repository.TryClaimQueuedAsync(tenant, message.Id, now)));
                Assert.Single(claims.Where(x => x));
                var stored = (await repository.GetByIdAsync(tenant, message.Id))!;
                Assert.Equal(SmsQueueStatus.Processing, stored.QueueStatus);
                Assert.Equal(SmsStatus.Pending, stored.Status);
                Assert.Single(await repository.GetStatusHistoryAsync(tenant, message.Id));
                Assert.False(await repository.TryClaimQueuedAsync(tenant, message.Id, now));
            }
            Assert.Equal(SmsQueueStatus.Scheduled, (await repository.GetByIdAsync(tenant, future.Id))!.QueueStatus);
        }
        finally
        {
            await connection.ExecuteAsync("""
                DELETE FROM SmsMessageStatusHistory WHERE TenantId IN (@Tenant, @Other);
                DELETE FROM SmsMessages WHERE TenantId IN (@Tenant, @Other);
                DELETE FROM Tenants WHERE Id IN (@Tenant, @Other);
                """, new { Tenant = tenant, Other = other });
        }

        SmsMessage Message(SmsQueueStatus queueStatus, DateTimeOffset? scheduledAt) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenant, Provider = "Twilio",
            From = "+15550000001", To = "+15550000002", Body = "concurrency test",
            Direction = SmsDirection.Outbound, Status = SmsStatus.Pending,
            QueueStatus = queueStatus, CreatedAt = now.AddMinutes(-2), ScheduledAtUtc = scheduledAt
        };
    }
}
