#!/usr/bin/env bash
# Removes HS Karaoke: service, player autostart, automatic sign-in set by install.sh, ufw rules, program files.
#   sudo /opt/hskaraoke/uninstall.sh                # keeps /var/lib/hskaraoke (library and downloaded media)
#   sudo /opt/hskaraoke/uninstall.sh --remove-data  # also PERMANENTLY deletes the library and all media
set -euo pipefail

INSTALL_DIR=/opt/hskaraoke
REMOVE_DATA=0
[[ "${1:-}" == "--remove-data" ]] && REMOVE_DATA=1
[[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }

systemctl disable --now hskaraoke 2>/dev/null || true
rm -f /etc/systemd/system/hskaraoke.service
systemctl daemon-reload

pkill -f "$INSTALL_DIR/player/HSKaraoke.Player" 2>/dev/null || true
rm -f /etc/xdg/autostart/hskaraoke-player.desktop
for f in /home/*/.config/autostart/hskaraoke-player.desktop; do [[ -f "$f" ]] && rm -f "$f"; done

rm -f /etc/lightdm/lightdm.conf.d/50-hskaraoke.conf
for f in /etc/gdm3/custom.conf /etc/gdm/custom.conf; do
  if [[ -f "$f.hskaraoke-backup" ]]; then mv -f "$f.hskaraoke-backup" "$f"; echo "Restored $f"; fi
done

if command -v ufw >/dev/null; then
  for net in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16; do ufw delete allow from "$net" to any port 8080 proto tcp >/dev/null 2>&1 || true; done
fi

rm -rf "$INSTALL_DIR"
echo "Removed $INSTALL_DIR."

if [[ $REMOVE_DATA -eq 1 ]]; then
  read -r -p "Permanently delete /var/lib/hskaraoke (library and all downloaded media)? Type yes: " answer
  if [[ "$answer" == "yes" ]]; then rm -rf /var/lib/hskaraoke /var/cache/hskaraoke; echo "Data removed."; else echo "Kept data."; fi
else
  echo "Kept data in /var/lib/hskaraoke."
fi
userdel hskaraoke 2>/dev/null || true
