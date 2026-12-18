#!/usr/bin/env bash
# Installs (or upgrades) the HS Karaoke server as a systemd service that starts at boot.
#
#   dotnet publish src/HSKaraoke.Server -c Release -r linux-x64 --self-contained -o publish/linux-x64
#   sudo installer/linux/install.sh publish/linux-x64
#
# Program files go to /opt/hskaraoke; data stays in /var/lib/hskaraoke and is never touched on upgrade.
set -euo pipefail

SRC="${1:?usage: install.sh <published folder>}"
INSTALL_DIR=/opt/hskaraoke
UNIT=/etc/systemd/system/hskaraoke.service
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

[[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
[[ -x "$SRC/HSKaraoke.Server" ]] || { echo "$SRC/HSKaraoke.Server not found. Run dotnet publish first." >&2; exit 1; }

id -u hskaraoke >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin hskaraoke

systemctl stop hskaraoke 2>/dev/null || true
mkdir -p "$INSTALL_DIR"
cp -a "$SRC"/. "$INSTALL_DIR"/
chown -R root:root "$INSTALL_DIR"
chmod 755 "$INSTALL_DIR/HSKaraoke.Server"

install -m 644 "$HERE/hskaraoke.service" "$UNIT"
systemctl daemon-reload
systemctl enable --now hskaraoke

# Open the port if ufw is the active firewall.
if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then
  ufw allow 8080/tcp comment "HS Karaoke"
fi

for _ in $(seq 30); do
  if curl -fsS http://localhost:8080/health; then echo; break; fi
  sleep 1
done
echo "Logs: journalctl -u hskaraoke -f    Data: /var/lib/hskaraoke"
echo "Set the host password from a browser on this machine: http://localhost:8080"
