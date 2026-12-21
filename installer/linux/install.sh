#!/usr/bin/env bash
# Installs (or upgrades) HS Karaoke from an unpacked release folder (installer/Build-Release.ps1 -Runtime linux-x64).
#
#   sudo ./install.sh                                  # server service + player for whoever signs in to the desktop
#   sudo ./install.sh --kiosk-user karaoke --autologin # player only for that user, who is signed in at boot
#
# Server: systemd service, program files in /opt/hskaraoke, data in /var/lib/hskaraoke (never touched on upgrade).
# Player: desktop autostart entry; its --watchdog restarts it if it crashes.
# --autologin: GDM (Ubuntu/Debian GNOME) or LightDM. The user must already exist; this script never handles passwords.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$HERE"
INSTALL_DIR=/opt/hskaraoke
UNIT=/etc/systemd/system/hskaraoke.service
PORT=8080
KIOSK_USER=""
AUTOLOGIN=0
SKIP_PLAYER=0

usage() { sed -n '2,10p' "$0"; exit "${1:-0}"; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --source) SRC="$2"; shift 2 ;;
    --kiosk-user) KIOSK_USER="$2"; shift 2 ;;
    --autologin) AUTOLOGIN=1; shift ;;
    --skip-player) SKIP_PLAYER=1; shift ;;
    -h|--help) usage 0 ;;
    *) echo "Unknown option $1" >&2; usage 1 ;;
  esac
done

[[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
[[ -f "$SRC/server/HSKaraoke.Server" ]] || { echo "$SRC/server/HSKaraoke.Server not found. Run this from a release folder." >&2; exit 1; }
if [[ $AUTOLOGIN -eq 1 && -z "$KIOSK_USER" ]]; then echo "--autologin needs --kiosk-user." >&2; exit 1; fi
if [[ -n "$KIOSK_USER" ]] && ! id -u "$KIOSK_USER" >/dev/null 2>&1; then
  echo "User $KIOSK_USER doesn't exist. Create it first, e.g.: sudo adduser $KIOSK_USER" >&2; exit 1
fi

step() { echo; echo "== $*"; }
warn() { echo "WARNING: $*" >&2; }

step "Checking tools"
for tool in yt-dlp ffmpeg ffprobe; do
  command -v "$tool" >/dev/null || warn "$tool not found on PATH: imports and downloads will fail (e.g. sudo apt install ffmpeg; yt-dlp from https://github.com/yt-dlp/yt-dlp/releases)."
done
command -v deno >/dev/null || warn "deno not found on PATH: yt-dlp may fail on some YouTube videos (https://deno.com)."
if [[ $SKIP_PLAYER -eq 0 ]] && ! ldconfig -p | grep -q 'libmpv\.so\.2'; then
  warn "libmpv.so.2 not found: the player will not start (Debian/Ubuntu: sudo apt install libmpv2)."
fi

step "Server"
id -u hskaraoke >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin hskaraoke
systemctl stop hskaraoke 2>/dev/null || true
if [[ -f "$INSTALL_DIR/HSKaraoke.Server" ]]; then
  warn "An older single-folder install is in $INSTALL_DIR. The new layout uses server/ and player/; delete the old files after checking."
fi
mkdir -p "$INSTALL_DIR/server"
# Mirror: files no longer in the release are removed on upgrade.
rm -rf "$INSTALL_DIR/server.new" && cp -a "$SRC/server" "$INSTALL_DIR/server.new"
rm -rf "$INSTALL_DIR/server" && mv "$INSTALL_DIR/server.new" "$INSTALL_DIR/server"
chmod 755 "$INSTALL_DIR/server/HSKaraoke.Server"
[[ -f "$SRC/VERSION" ]] && cp "$SRC/VERSION" "$INSTALL_DIR/VERSION"
cp "$HERE/uninstall.sh" "$INSTALL_DIR/uninstall.sh" && chmod 755 "$INSTALL_DIR/uninstall.sh"
chown -R root:root "$INSTALL_DIR"
install -m 644 "$HERE/hskaraoke.service" "$UNIT"
systemctl daemon-reload
systemctl enable --now hskaraoke

# Phones on the local network only, if ufw is the active firewall.
if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then
  for net in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16; do
    ufw allow from "$net" to any port "$PORT" proto tcp comment "HS Karaoke" >/dev/null
  done
  echo "ufw: port $PORT open to private networks."
fi

if [[ $SKIP_PLAYER -eq 0 ]]; then
  step "Player"
  rm -rf "$INSTALL_DIR/player.new" && cp -a "$SRC/player" "$INSTALL_DIR/player.new"
  rm -rf "$INSTALL_DIR/player" && mv "$INSTALL_DIR/player.new" "$INSTALL_DIR/player"
  chmod 755 "$INSTALL_DIR/player/HSKaraoke.Player"
  chown -R root:root "$INSTALL_DIR/player"

  desktop="[Desktop Entry]
Type=Application
Name=HS Karaoke Player
Comment=Karaoke player full screen on the TV
Exec=$INSTALL_DIR/player/HSKaraoke.Player --watchdog --server http://localhost:$PORT/
X-GNOME-Autostart-enabled=true
NoDisplay=true"
  if [[ -n "$KIOSK_USER" ]]; then
    home="$(getent passwd "$KIOSK_USER" | cut -d: -f6)"
    install -d -o "$KIOSK_USER" -g "$(id -gn "$KIOSK_USER")" "$home/.config" "$home/.config/autostart"
    printf '%s\n' "$desktop" > "$home/.config/autostart/hskaraoke-player.desktop"
    chown "$KIOSK_USER:" "$home/.config/autostart/hskaraoke-player.desktop"
    echo "Player starts when $KIOSK_USER signs in."
  else
    printf '%s\n' "$desktop" > /etc/xdg/autostart/hskaraoke-player.desktop
    echo "Player starts when anyone signs in to the desktop."
  fi
fi

if [[ $AUTOLOGIN -eq 1 ]]; then
  step "Automatic sign-in as $KIOSK_USER"
  if [[ -d /etc/lightdm ]] && command -v lightdm >/dev/null; then
    mkdir -p /etc/lightdm/lightdm.conf.d
    printf '[Seat:*]\nautologin-user=%s\nautologin-user-timeout=0\n' "$KIOSK_USER" > /etc/lightdm/lightdm.conf.d/50-hskaraoke.conf
    echo "LightDM: /etc/lightdm/lightdm.conf.d/50-hskaraoke.conf"
  else
    gdm=""
    for f in /etc/gdm3/custom.conf /etc/gdm/custom.conf; do [[ -f "$f" ]] && gdm="$f" && break; done
    if [[ -n "$gdm" ]]; then
      [[ -f "$gdm.hskaraoke-backup" ]] || cp -p "$gdm" "$gdm.hskaraoke-backup"
      sed -i -E '/^\s*#?\s*AutomaticLogin(Enable)?\s*=/d' "$gdm"
      grep -q '^\[daemon\]' "$gdm" || printf '\n[daemon]\n' >> "$gdm"
      sed -i "/^\[daemon\]/a AutomaticLoginEnable=true\nAutomaticLogin=$KIOSK_USER" "$gdm"
      echo "GDM: $gdm (original saved as $gdm.hskaraoke-backup)"
    else
      warn "Neither LightDM nor GDM found; set up automatic sign-in for $KIOSK_USER in your display manager."
    fi
  fi
fi

step "Checking the server"
for _ in $(seq 30); do
  if curl -fsS "http://localhost:$PORT/health"; then echo; break; fi
  sleep 1
done
echo "Logs: journalctl -u hskaraoke -f    Data: /var/lib/hskaraoke    Uninstall: sudo $INSTALL_DIR/uninstall.sh"
echo "Set the admin password from a browser on this machine: http://localhost:$PORT/admin"
[[ $SKIP_PLAYER -eq 1 ]] || echo "Reboot to check: the TV should show the HS Karaoke join screen without a keyboard."
echo "Turn off the desktop's screen blanking and lock for the TV user (the player also blocks idle while it runs)."
