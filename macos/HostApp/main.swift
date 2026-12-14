// The test host of the File Provider extension: in the release the .NET app's MatDrive.app is the host (scripts/release-macos.sh).
// Launching it once registers the embedded extension with the system (pluginkit); it quits at once. Domains are managed with
// Contents/MacOS/matdrive-fpctl.
import Foundation

print("MatDrive test host: the File Provider extension is registered; manage domains with Contents/MacOS/matdrive-fpctl")
exit(0)
