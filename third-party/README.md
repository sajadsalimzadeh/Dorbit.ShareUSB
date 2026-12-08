# Bundled USB/IP dependencies

These are unmodified, separately installed programs. Dorbit invokes their CLIs; it does not implement a kernel driver.

| Component | Pinned release | License | Upstream |
| --- | --- | --- | --- |
| usbipd-win, provider service | 5.3.0 | GPL-3.0-only and bundled component notices | https://github.com/dorssel/usbipd-win/tree/v5.3.0 |
| USBip / usbip-win2, receiving driver | 0.9.8.1 | BSD-2-Clause and bundled component notices | https://github.com/vadimgrn/usbip-win2/tree/v.0.9.8.1 |

Installers for Windows x64 and ARM64 are embedded in ShareUSB. Exact release metadata, SHA-256 digests, license texts, and the tagged upstream source archives are included here and copied beside the published application. The source archives contain additional license notices and build instructions. Preserve this directory when distributing the application; preserve the vendors' installer prompts and notices.

The provider installer installs the USBIP Device Host service and a LAN firewall allow rule. Before sharing, Dorbit requests consent to add its own external-inbound block rule on raw TCP 3240, preserving IPv4 loopback access. The receiving installer can restart USB hubs and may require a reboot. Dorbit does not enable test-signing, disable Secure Boot, or install drivers without user confirmation.

The framework/Avalonia packages retain their upstream licenses and notices in their distributions and NuGet metadata.
