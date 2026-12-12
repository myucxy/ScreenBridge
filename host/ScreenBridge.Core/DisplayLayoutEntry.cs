using System.Text.Json.Serialization;

namespace ScreenBridge;

sealed record DisplayLayoutEntry(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("receiver_fingerprint")] string ReceiverFingerprint,
    [property: JsonPropertyName("connector")] string Connector,
    [property: JsonPropertyName("edid_sha256")] string? EdidSha256,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("rotation")] int Rotation = 0);
