using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// AuthRequest packet payload for requesting authentication.
/// Sent from server to client when PIN is required.
/// </summary>
public class AuthRequestPacket
{
    /// <summary>
    /// Indicates whether PIN authentication is required
    /// </summary>
    [JsonPropertyName("pinRequired")]
    public bool PinRequired { get; set; }
  
    /// <summary>
    /// Optional challenge nonce for enhanced security
    /// </summary>
    [JsonPropertyName("challenge")]
    public string? Challenge { get; set; }
}

/// <summary>
/// AuthResponse packet payload for authentication response.
/// Sent from client to server with PIN.
/// </summary>
public class AuthResponsePacket
{
    /// <summary>
    /// PIN code for authentication
    /// </summary>
    [JsonPropertyName("pin")]
    public string Pin { get; set; } = string.Empty;

    /// <summary>
    /// Response to challenge if provided
    /// </summary>
    [JsonPropertyName("challengeResponse")]
    public string? ChallengeResponse { get; set; }
}

/// <summary>
/// AuthSuccess packet payload for successful authentication.
/// Sent from server to client.
/// </summary>
public class AuthSuccessPacket
{
    /// <summary>
    /// Session ID assigned to the client
    /// </summary>
    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// AuthFailure packet payload for failed authentication.
/// Sent from server to client.
/// </summary>
public class AuthFailurePacket
{
    /// <summary>
    /// Reason for authentication failure
    /// </summary>
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}
