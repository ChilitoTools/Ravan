# Security Policy / سیاست امنیتی

Ravan (روان) is designed to operate safely and locally on Windows 10 and 11 x64:

- **100% Local & Offline:** No telemetry, analytics, ads, or outbound network connections are made by the application (except explicit user-initiated actions such as clicking GitHub links or running the Ping test).
- **Security Protections Preserved:** Ravan never disables Windows Defender, Windows Firewall, SmartScreen, core audio, display drivers, or active VPN services.
- **Reversible Backups:** All registry and service modifications are recorded locally in `%LOCALAPPDATA%\Ravan\tweak-backups.json` and can be rolled back in one click.
- **SHA-256 Verification:** Every official release includes a published SHA-256 checksum on the GitHub Releases page.

## Reporting a Vulnerability
If you discover a security issue, please open a private security advisory on GitHub or report it via [GitHub Issues](https://github.com/ChilitoTools/Ravan/issues) (without posting sensitive exploit details publicly).
