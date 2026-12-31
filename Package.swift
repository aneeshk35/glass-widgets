// swift-tools-version:5.10
import PackageDescription

let package = Package(
    name: "GlassWidgets",
    platforms: [.macOS(.v14)],
    targets: [
        .target(
            name: "CSystem",
            linkerSettings: [.linkedFramework("IOKit"), .linkedFramework("CoreGraphics"), .linkedFramework("Security")]
        ),
        .executableTarget(
            name: "GlassWidgets",
            dependencies: ["CSystem"],
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("SwiftUI"),
                .linkedFramework("IOKit"),
                .linkedFramework("Network"),
            ]
        ),
    ]
)
