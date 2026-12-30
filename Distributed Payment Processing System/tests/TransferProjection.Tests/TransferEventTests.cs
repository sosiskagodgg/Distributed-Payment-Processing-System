using System.Text.Json;
using System.Text.Json.Nodes;
using TransferProjection.Worker;

namespace TransferProjection.Tests;

public sealed class TransferEventTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static TransferEvent Event(Guid transferId, long version, string status) =>
        new(1, Guid.NewGuid(), transferId, version, status, DateTimeOffset.UtcNow);

    [Fact]
    public void ReadsVersionZero()
    {
        var message = Event(Guid.NewGuid(), 0, "Created");
        Assert.Equal(message, TransferEvent.Parse(message.TransferId.ToString("D"),
            JsonSerializer.Serialize(message, Options)));
    }

    [Theory]
    [InlineData("schemaVersion", "2")]
    [InlineData("transferVersion", "-1")]
    [InlineData("status", "\"Unknown\"")]
    [InlineData("eventId", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("occurredAt", "\"0001-01-01T00:00:00+00:00\"")]
    public void RejectsInvalidContract(string property, string value)
    {
        var message = Event(Guid.NewGuid(), 0, "Created");
        var json = JsonSerializer.SerializeToNode(message, Options)!.AsObject();
        json[property] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() =>
            TransferEvent.Parse(message.TransferId.ToString("D"), json.ToJsonString()));
    }

    [Fact]
    public void RejectsMissingVersionAndWrongKey()
    {
        var message = Event(Guid.NewGuid(), 0, "Created");
        var json = JsonSerializer.SerializeToNode(message, Options)!.AsObject();
        Assert.Throws<InvalidDataException>(() => TransferEvent.Parse(Guid.NewGuid().ToString("D"), json.ToJsonString()));
        json.Remove("transferVersion");
        Assert.Throws<JsonException>(() => TransferEvent.Parse(message.TransferId.ToString("D"), json.ToJsonString()));
    }
}
