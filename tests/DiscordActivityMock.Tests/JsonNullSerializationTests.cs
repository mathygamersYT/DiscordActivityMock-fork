using System.Text.Json.Nodes;
using Xunit;

namespace DiscordActivityMockV2.Tests
{
    /// <summary>Guards the hand-built request bodies in QuestApi.cs: a JSON null must survive serialization.</summary>
    public class JsonNullSerializationTests
    {
        [Fact]
        public void IndexerAssignedNull_SerializesAsJsonNull()
        {
            var body = new JsonObject
            {
                ["location"] = 11,
                ["is_targeted"] = false,
                ["metadata_raw"] = null,
            };

            string json = body.ToJsonString().Replace(" ", "");

            Assert.Contains("\"metadata_raw\":null", json);
        }

        [Fact]
        public void ParsedNull_SerializesAsJsonNull()
        {
            var body = new JsonObject();
            body["metadata_raw"] = JsonNode.Parse("null");

            string json = body.ToJsonString().Replace(" ", "");

            Assert.Contains("\"metadata_raw\":null", json);
        }
    }
}