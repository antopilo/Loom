// Nobody runs this app. scripts/ios.ps1 -Device builds this project (project.yml) once per run with -allowProvisioningUpdates, so Xcode creates the Apple
// Development certificate and the team's profiles for dev.lokn.ios and the Live Activity's dev.lokn.ios.activity, and renews them (a free team's
// profiles last 7 days); Loom for iPhone and its extension are then signed with them. Same bundle identifiers as Mobile/Lokn.iOS and Mobile/LiveActivity.
import UIKit

UIApplicationMain( CommandLine.argc, CommandLine.unsafeArgv, nil, nil )
