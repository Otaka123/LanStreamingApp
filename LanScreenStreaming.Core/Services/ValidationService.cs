using System.Net;
using System.Net.Sockets;

namespace LanScreenStreaming.Core.Services;

/// <summary>
/// Service for validating user inputs such as IP addresses, ports, and PINs.
/// Implements Requirements 3, 5, 13
/// </summary>
public class ValidationService
{
    /// <summary>
    /// Validates an IPv4 address format.
    /// </summary>
    /// <param name="ipAddress">The IP address string to validate</param>
    /// <param name="errorMessage">Error message if validation fails</param>
    /// <returns>True if valid, false otherwise</returns>
    public bool ValidateIpAddress(string ipAddress, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            errorMessage = "IP address cannot be empty";
            return false;
        }

        if (!IPAddress.TryParse(ipAddress, out var parsedIp))
        {
            errorMessage = "Invalid IP address format. Please enter a valid IPv4 address (e.g., 192.168.1.100)";
            return false;
        }

        // Ensure it's IPv4
        if (parsedIp.AddressFamily != AddressFamily.InterNetwork)
        {
            errorMessage = "Only IPv4 addresses are supported";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates a port number.
    /// </summary>
    /// <param name="port">The port number to validate</param>
    /// <param name="errorMessage">Error message if validation fails</param>
    /// <returns>True if valid, false otherwise</returns>
    public bool ValidatePort(int port, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (port < 1024 || port > 65535)
        {
            errorMessage = "Port must be between 1024 and 65535";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates a PIN for authentication.
    /// </summary>
    /// <param name="pin">The PIN to validate</param>
    /// <param name="errorMessage">Error message if validation fails</param>
    /// <returns>True if valid, false otherwise</returns>
    public bool ValidatePin(string pin, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(pin))
        {
            errorMessage = "PIN cannot be empty";
            return false;
        }

        if (pin.Length < 4 || pin.Length > 8)
        {
            errorMessage = "PIN must be 4 to 8 digits long";
            return false;
        }

        if (!pin.All(char.IsDigit))
        {
            errorMessage = "PIN must contain only numeric digits";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates bitrate setting.
    /// </summary>
    /// <param name="bitrate">Bitrate in Kbps</param>
    /// <param name="errorMessage">Error message if validation fails</param>
    /// <returns>True if valid, false otherwise</returns>
    public bool ValidateBitrate(int bitrate, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (bitrate < 500 || bitrate > 50000)
        {
            errorMessage = "Bitrate must be between 500 Kbps and 50 Mbps";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates framerate setting.
    /// </summary>
    /// <param name="framerate">Framerate in FPS</param>
    /// <param name="errorMessage">Error message if validation fails</param>
    /// <returns>True if valid, false otherwise</returns>
    public bool ValidateFramerate(int framerate, out string errorMessage)
    {
        errorMessage = string.Empty;

        var validFramerates = new[] { 15, 24, 30, 60 };
        if (!validFramerates.Contains(framerate))
        {
            errorMessage = "Framerate must be one of: 15, 24, 30, or 60 fps";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks if a port is available for binding.
    /// </summary>
    /// <param name="port">The port to check</param>
    /// <returns>True if available, false if in use</returns>
    public bool IsPortAvailable(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asynchronously validates if a port is available for binding.
    /// </summary>
    /// <param name="port">The port to check</param>
    /// <returns>Tuple of (isValid, errorMessage)</returns>
    public async Task<(bool IsValid, string ErrorMessage)> ValidatePortAvailabilityAsync(int port)
    {
        if (!ValidatePort(port, out var portError))
        {
            return (false, portError);
        }

        var isAvailable = await Task.Run(() => IsPortAvailable(port));
        return (isAvailable, isAvailable ? string.Empty : $"Port {port} is already in use");
    }

    /// <summary>
    /// Asynchronously validates network reachability to a host and port.
    /// </summary>
    /// <param name="host">The host IP address or hostname</param>
    /// <param name="port">The port to connect to</param>
    /// <param name="timeoutMs">Connection timeout in milliseconds (default 3000)</param>
    /// <returns>Tuple of (isReachable, errorMessage)</returns>
    public async Task<(bool IsReachable, string ErrorMessage)> ValidateNetworkReachabilityAsync(string host, int port, int timeoutMs = 3000)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return (false, "Host cannot be empty");
        }

        if (!ValidatePort(port, out var portError))
        {
            return (false, portError);
        }

        try
        {
            using var tcpClient = new TcpClient();
            var connectTask = tcpClient.ConnectAsync(host, port);
            var timeoutTask = Task.Delay(timeoutMs);

            var completedTask = await Task.WhenAny(connectTask, timeoutTask);

            if (completedTask == timeoutTask)
            {
                tcpClient.Close();
                return (false, $"Connection to {host}:{port} timed out after {timeoutMs}ms");
            }

            if (connectTask.IsFaulted)
            {
                return (false, $"Failed to connect to {host}:{port}: {connectTask.Exception?.InnerException?.Message ?? "Unknown error"}");
            }

            tcpClient.Close();
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, $"Network reachability check failed: {ex.Message}");
        }
    }
}
