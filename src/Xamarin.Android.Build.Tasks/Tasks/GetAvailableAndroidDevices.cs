#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Android.Build.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Xamarin.Android.Tools;

namespace Xamarin.Android.Tasks
{
	/// <summary>
	/// MSBuild task that queries available Android devices and emulators using 'adb devices -l'.
	/// Returns a list of devices with metadata for device selection in dotnet run.
	/// </summary>
	public class GetAvailableAndroidDevices : AndroidToolTask
	{
		public override string TaskPrefix => "GAAD";

		[Output]
		public ITaskItem [] Devices { get; set; } = Array.Empty<ITaskItem> ();

		protected override string ToolName => OS.IsWindows ? "adb.exe" : "adb";

		protected override string GenerateFullPathToTool ()
		{
			return Path.Combine (ToolPath, ToolExe);
		}

		protected override string GenerateCommandLineCommands ()
		{
			return "devices -l";
		}

		public override bool RunTask ()
		{
			// First, ensure adb server is started
			if (!StartAdbServer ()) {
				Log.LogWarning ("Failed to start adb server");
			}

			// Now run 'adb devices -l' to get the device list
			var devices = new List<ITaskItem> ();
			var output = new StringBuilder ();
			var startInfo = GetProcessStartInfo ();

			try {
				using (var process = new Process { StartInfo = startInfo }) {
					process.OutputDataReceived += (sender, e) => {
						if (!string.IsNullOrEmpty (e.Data)) {
							output.AppendLine (e.Data);
						}
					};
					process.ErrorDataReceived += (sender, e) => {
						if (!string.IsNullOrEmpty (e.Data)) {
							Log.LogWarning (e.Data);
						}
					};

					process.Start ();
					process.BeginOutputReadLine ();
					process.BeginErrorReadLine ();
					process.WaitForExit ();

					if (process.ExitCode != 0) {
						Log.LogError ($"adb devices command failed with exit code {process.ExitCode}");
						return false;
					}
				}

				devices = ParseAdbDevicesOutput (output.ToString ());
				Devices = devices.ToArray ();

				Log.LogMessage (MessageImportance.Low, $"Found {Devices.Length} Android device(s)/emulator(s)");

				return !Log.HasLoggedErrors;
			}
			catch (Exception ex) {
				Log.LogErrorFromException (ex);
				return false;
			}
		}

		private ProcessStartInfo GetProcessStartInfo ()
		{
			var toolPath = GenerateFullPathToTool ();
			var arguments = GenerateCommandLineCommands ();

			return new ProcessStartInfo {
				FileName = toolPath,
				Arguments = arguments,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true,
				StandardOutputEncoding = Encoding.UTF8,
				StandardErrorEncoding = Encoding.UTF8,
			};
		}

		private bool StartAdbServer ()
		{
			try {
				var toolPath = GenerateFullPathToTool ();
				var startInfo = new ProcessStartInfo {
					FileName = toolPath,
					Arguments = "start-server",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true,
				};

				using (var process = Process.Start (startInfo)) {
					if (process != null) {
						process.WaitForExit (5000); // 5 second timeout
						return process.ExitCode == 0;
					}
				}
			}
			catch (Exception ex) {
				Log.LogMessage (MessageImportance.Low, $"Failed to start adb server: {ex.Message}");
			}

			return false;
		}

		/// <summary>
		/// Parses the output of 'adb devices -l' command.
		/// Example output:
		/// List of devices attached
		/// emulator-5554          device product:sdk_gphone64_arm64 model:sdk_gphone64_arm64 device:emu64a transport_id:1
		/// 0A041FDD400327         device usb:1-1 product:raven model:Pixel_6_Pro device:raven transport_id:2
		/// </summary>
		private List<ITaskItem> ParseAdbDevicesOutput (string output)
		{
			var devices = new List<ITaskItem> ();
			var lines = output.Split (new [] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

			// Pattern to match device lines: <serial> <state> [key:value ...]
			// Example: emulator-5554          device product:sdk_gphone64_arm64 model:sdk_gphone64_arm64
			var devicePattern = new Regex (@"^([^\s]+)\s+(device|offline|unauthorized|no permissions)\s*(.*)$", RegexOptions.Compiled);

			foreach (var line in lines) {
				// Skip the header line "List of devices attached"
				if (line.Contains ("List of devices") || string.IsNullOrWhiteSpace (line))
					continue;

				var match = devicePattern.Match (line);
				if (!match.Success)
					continue;

				var serial = match.Groups [1].Value.Trim ();
				var state = match.Groups [2].Value.Trim ();
				var properties = match.Groups [3].Value.Trim ();

				// Parse key:value pairs from the properties string
				var propDict = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);
				if (!string.IsNullOrWhiteSpace (properties)) {
					// Split by whitespace and parse key:value pairs
					var pairs = properties.Split (new [] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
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

		private string BuildDeviceDescription (string serial, Dictionary<string, string> properties, string deviceType)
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

		private string MapAdbStateToStatus (string adbState)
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
	}
}
