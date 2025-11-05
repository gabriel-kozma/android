#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Xamarin.Android.Tasks;

/// <summary>
/// MSBuild task that queries available Android devices and emulators using 'adb devices -l'.
/// Returns a list of devices with metadata for device selection in dotnet run.
/// </summary>
public class GetAvailableAndroidDevices : AndroidAdb
{
    // Pattern to match device lines: <serial> <state> [key:value ...]
    // Example: emulator-5554          device product:sdk_gphone64_arm64 model:sdk_gphone64_arm64
    static readonly Regex AdbDevicesRegex = new(@"^([^\s]+)\s+(device|offline|unauthorized|no permissions)\s*(.*)$", RegexOptions.Compiled);

    readonly List<string> output = [];

    [Output]
    public ITaskItem [] Devices { get; set; } = [];

    public GetAvailableAndroidDevices ()
    {
        Command = "devices";
        Arguments = "-l";
    }

    protected override void LogEventsFromTextOutput (string singleLine, MessageImportance messageImportance)
    {
        base.LogEventsFromTextOutput (singleLine, messageImportance);
        output.Add (singleLine);
    }

    protected override void LogToolCommand (string message)
    {
        // Suppress command logging for cleaner output
        Log.LogMessage (MessageImportance.Low, message);
    }

    public override bool RunTask ()
    {
        if (!base.RunTask ())
            return false;

        var devices = ParseAdbDevicesOutput (output);

        // For emulators, try to get the AVD display name
        foreach (var device in devices) {
            if (device.GetMetadata ("Type") == "Emulator") {
                var serial = device.ItemSpec;
                var avdName = GetEmulatorAvdDisplayName (serial);
                if (!string.IsNullOrEmpty (avdName)) {
                    device.SetMetadata ("Description", avdName);
                }
            }
        }

        Devices = devices.ToArray ();

        Log.LogMessage (MessageImportance.Low, $"Found {Devices.Length} Android device(s)/emulator(s)");

        return !Log.HasLoggedErrors;
    }

    /// <summary>
    /// Parses the output of 'adb devices -l' command.
    /// Example output:
    /// List of devices attached
    /// emulator-5554          device product:sdk_gphone64_arm64 model:sdk_gphone64_arm64 device:emu64a transport_id:1
    /// 0A041FDD400327         device usb:1-1 product:raven model:Pixel_6_Pro device:raven transport_id:2
    /// </summary>
    List<ITaskItem> ParseAdbDevicesOutput (List<string> lines)
    {
        var devices = new List<ITaskItem> ();

        foreach (var line in lines) {
            // Skip the header line "List of devices attached"
            if (line.Contains ("List of devices") || string.IsNullOrWhiteSpace (line))
                continue;

            var match = AdbDevicesRegex.Match (line);
            if (!match.Success)
                continue;

            var serial = match.Groups [1].Value.Trim ();
            var state = match.Groups [2].Value.Trim ();
            var properties = match.Groups [3].Value.Trim ();

            // Parse key:value pairs from the properties string
            var propDict = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace (properties)) {
                // Split by whitespace and parse key:value pairs
                var pairs = properties.Split ([' '], StringSplitOptions.RemoveEmptyEntries);
                foreach (var pair in pairs) {
                    var colonIndex = pair.IndexOf (':');
                    if (colonIndex > 0 && colonIndex < pair.Length - 1) {
                        var key = pair.Substring (0, colonIndex);
                        var value = pair.Substring (colonIndex + 1);
                        propDict [key] = value;
                    }
                }
            }

            // Determine device type: Emulator or Device
            var deviceType = serial.StartsWith ("emulator-", StringComparison.OrdinalIgnoreCase) ? "Emulator" : "Device";

            // Build a friendly description
            var description = BuildDeviceDescription (serial, propDict, deviceType);

            // Map adb state to device status
            var status = MapAdbStateToStatus (state);

            // Create the MSBuild item
            var item = new TaskItem (serial);
            item.SetMetadata ("Description", description);
            item.SetMetadata ("Type", deviceType);
            item.SetMetadata ("Status", status);

            // Add optional metadata for additional information
            if (propDict.TryGetValue ("model", out var model))
                item.SetMetadata ("Model", model);
            if (propDict.TryGetValue ("product", out var product))
                item.SetMetadata ("Product", product);
            if (propDict.TryGetValue ("device", out var device))
                item.SetMetadata ("Device", device);
            if (propDict.TryGetValue ("transport_id", out var transportId))
                item.SetMetadata ("TransportId", transportId);

            devices.Add (item);
        }

        return devices;
    }

    static string BuildDeviceDescription (string serial, Dictionary<string, string> properties, string deviceType)
    {
        // Try to build a human-friendly description
        // Priority: model > product > device > serial

        if (properties.TryGetValue ("model", out var model) && !string.IsNullOrEmpty (model)) {
            // Clean up model name - replace underscores with spaces
            model = model.Replace ('_', ' ');
            return model;
        }

        if (properties.TryGetValue ("product", out var product) && !string.IsNullOrEmpty (product)) {
            product = product.Replace ('_', ' ');
            return product;
        }

        if (properties.TryGetValue ("device", out var device) && !string.IsNullOrEmpty (device)) {
            device = device.Replace ('_', ' ');
            return device;
        }

        // Fallback to serial number
        return serial;
    }

    static string MapAdbStateToStatus (string adbState)
    {
        // Map adb device states to the spec's status values
        return adbState.ToLowerInvariant () switch {
            "device" => "Online",
            "offline" => "Offline",
            "unauthorized" => "Unauthorized",
            "no permissions" => "NoPermissions",
            _ => "Unknown",
        };
    }

    /// <summary>
    /// Queries the emulator for its AVD display name using 'adb -s <serial> emu avd name',
    /// then looks up the display name from the AVD config.ini file.
    /// </summary>
    string? GetEmulatorAvdDisplayName (string serial)
    {
        try {
            // Query the AVD name from the running emulator
            var avdName = QueryEmulatorAvdName (serial);
            if (string.IsNullOrEmpty (avdName))
                return null;

            // Find the AVD config.ini file
            var avdHome = GetAvdHome ();
            if (string.IsNullOrEmpty (avdHome))
                return null;

            var configPath = System.IO.Path.Combine (avdHome, $"{avdName}.avd", "config.ini");
            if (!System.IO.File.Exists (configPath))
                return null;

            // Parse the config.ini file for avd.ini.displayname
            var lines = System.IO.File.ReadAllLines (configPath);
            foreach (var line in lines) {
                if (line.StartsWith ("avd.ini.displayname=", StringComparison.OrdinalIgnoreCase)) {
                    var displayName = line.Substring ("avd.ini.displayname=".Length).Trim ();
                    if (!string.IsNullOrEmpty (displayName))
                        return displayName;
                }
            }
        } catch (Exception ex) {
            Log.LogMessage (MessageImportance.Low, $"Failed to get AVD display name for {serial}: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Executes 'adb -s <serial> emu avd name' to get the AVD name.
    /// </summary>
    string? QueryEmulatorAvdName (string serial)
    {
        try {
            var startInfo = new System.Diagnostics.ProcessStartInfo {
                FileName = ToolExe,
                Arguments = $"-s {serial} emu avd name",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = System.Diagnostics.Process.Start (startInfo);
            if (process == null)
                return null;

            var output = process.StandardOutput.ReadToEnd ();
            process.WaitForExit ();

            if (process.ExitCode == 0) {
                // Output format is: "avd_name\nOK\n"
                var lines = output.Split (['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 0) {
                    var avdName = lines [0].Trim ();
                    // Verify it's not the "OK" response
                    if (!string.IsNullOrEmpty (avdName) && !avdName.Equals ("OK", StringComparison.OrdinalIgnoreCase))
                        return avdName;
                }
            }
        } catch (Exception ex) {
            Log.LogMessage (MessageImportance.Low, $"Failed to query AVD name for {serial}: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Gets the AVD home directory path.
    /// Checks ANDROID_AVD_HOME environment variable, then falls back to ~/.android/avd
    /// </summary>
    string? GetAvdHome ()
    {
        var avdHome = Environment.GetEnvironmentVariable ("ANDROID_AVD_HOME");
        if (!string.IsNullOrEmpty (avdHome) && System.IO.Directory.Exists (avdHome))
            return avdHome;

        var userHome = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty (userHome))
            return null;

        avdHome = System.IO.Path.Combine (userHome, ".android", "avd");
        if (System.IO.Directory.Exists (avdHome))
            return avdHome;

        return null;
    }
}
