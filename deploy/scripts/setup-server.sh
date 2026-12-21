#!/usr/bin/env bash
# One-time bootstrap of a fresh Ubuntu VPS (22.04 or 24.04) for Freeqy. The OWNER runs it by hand, as root.
# It is idempotent: running it again changes nothing that is already in place.
#
# Usage (as root):  bash setup-server.sh "<deploy user's SSH public key, e.g. ssh-ed25519 AAAA... freeqy-deploy>"
#
# What it does:
#   - installs Docker Engine and the compose plugin from Docker's official apt repository
#   - sets Docker's default log rotation (/etc/docker/daemon.json, only when the file does not exist)
#   - creates the `deploy` user (no password, SSH key only) in the docker group, with the given public key
#   - firewall (ufw): allows the SSH port(s) sshd listens on, 80/tcp, 443/tcp, 443/udp; denies other incoming
#   - creates /opt/freeqy/{edge,staging,production} owned by deploy
#
# Note: membership of the docker group is root-equivalent on this host; the deploy key must stay in GitHub
# Environment secrets only. Docker-published ports bypass ufw: the stacks publish only 80/443 (Caddy) and
# 127.0.0.1-only API ports, and never the database.
set -euo pipefail

DEPLOY_USER="deploy"
FREEQY_ROOT="/opt/freeqy"

log() { printf '[setup] %s\n' "$*"; }
die() { printf '[setup] ERROR: %s\n' "$*" >&2; exit 2; }

[ "$(id -u)" -eq 0 ] || die "run as root"
[ $# -eq 1 ] || die "usage: $0 \"<ssh public key>\""
pubkey="$1"
[[ "$pubkey" =~ ^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh.com)\ [A-Za-z0-9+/=]+(\ .*)?$ ]] \
  || die "that does not look like an SSH public key (expected 'ssh-ed25519 AAAA... comment')"

# shellcheck disable=SC1091
. /etc/os-release
[ "${ID:-}" = "ubuntu" ] || die "this script supports Ubuntu only (found ${ID:-unknown})"

export DEBIAN_FRONTEND=noninteractive

# --- Docker ---------------------------------------------------------------------------------------------------
if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
  log "installing Docker from download.docker.com"
  apt-get update -q
  apt-get install -y -q ca-certificates curl
  install -m 0755 -d /etc/apt/keyrings
  curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
  chmod a+r /etc/apt/keyrings/docker.asc
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu ${UBUNTU_CODENAME:-$VERSION_CODENAME} stable" \
    > /etc/apt/sources.list.d/docker.list
  apt-get update -q
  apt-get install -y -q docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
else
  log "Docker already installed: $(docker --version)"
fi

if [ ! -f /etc/docker/daemon.json ]; then
  log "setting Docker's default log rotation"
  install -d -m 0755 /etc/docker
  cat > /etc/docker/daemon.json <<'JSON'
{
  "log-driver": "json-file",
  "log-opts": { "max-size": "10m", "max-file": "5" }
}
JSON
  systemctl restart docker
fi
systemctl enable --now docker >/dev/null

# --- Deploy user ----------------------------------------------------------------------------------------------
if ! id "$DEPLOY_USER" >/dev/null 2>&1; then
  log "creating user $DEPLOY_USER"
  useradd --create-home --shell /bin/bash "$DEPLOY_USER"
fi
passwd -l "$DEPLOY_USER" >/dev/null # key-only login
usermod -aG docker "$DEPLOY_USER"

home="$(getent passwd "$DEPLOY_USER" | cut -d: -f6)"
install -d -m 0700 -o "$DEPLOY_USER" -g "$DEPLOY_USER" "$home/.ssh"
touch "$home/.ssh/authorized_keys"
if ! grep -qxF "$pubkey" "$home/.ssh/authorized_keys"; then
  printf '%s\n' "$pubkey" >> "$home/.ssh/authorized_keys"
  log "added the public key for $DEPLOY_USER"
fi
chown "$DEPLOY_USER:$DEPLOY_USER" "$home/.ssh/authorized_keys"
chmod 0600 "$home/.ssh/authorized_keys"

# --- Firewall -------------------------------------------------------------------------------------------------
apt-get install -y -q ufw >/dev/null
# Allow the port(s) sshd really listens on (it may not be 22), so enabling the firewall can't lock us out
ssh_ports=""
if command -v sshd >/dev/null 2>&1; then
  ssh_ports="$(sshd -T 2>/dev/null | awk '/^port /{print $2}' | sort -u | tr '\n' ' ')" || ssh_ports=""
  [ -n "${ssh_ports// /}" ] || ssh_ports="22"
fi
[ -n "${ssh_ports// /}" ] || die "could not find the SSH port (is openssh-server installed?): firewall NOT enabled"
ufw default deny incoming >/dev/null
ufw default allow outgoing >/dev/null
for port in $ssh_ports; do
  [[ "$port" =~ ^[0-9]+$ ]] || die "unexpected SSH port '$port': firewall NOT enabled"
  ufw allow "$port/tcp" >/dev/null
  log "firewall: allowed SSH on $port/tcp"
done
ufw allow 80/tcp >/dev/null
ufw allow 443/tcp >/dev/null
ufw allow 443/udp >/dev/null
ufw --force enable >/dev/null
log "firewall: $(ufw status | head -n 1)"

# --- Folders --------------------------------------------------------------------------------------------------
for d in "$FREEQY_ROOT" "$FREEQY_ROOT/edge" "$FREEQY_ROOT/staging" "$FREEQY_ROOT/production"; do
  install -d -m 0750 -o "$DEPLOY_USER" -g "$DEPLOY_USER" "$d"
done
log "created $FREEQY_ROOT/{edge,staging,production} owned by $DEPLOY_USER"

cat <<EOF

[setup] Done. Next steps (see docs/deployment.md):
  1. Recommended: turn off SSH password login (PasswordAuthentication no in /etc/ssh/sshd_config.d/) and
     enable unattended security upgrades (apt install unattended-upgrades).
  2. Point the DNS A records of the API and staging API domains at this server. Create A records only
     (no AAAA) unless you enable IPv6 in Docker: through Docker's userland proxy IPv6 clients reach the
     API as the gateway address, which breaks per-client rate limits and logged IPs.
  3. Save this host's key for the SSH_KNOWN_HOSTS secret, from your own machine:  ssh-keyscan -t ed25519 <server>
  4. Run the deploy workflow; it copies the stack files to $FREEQY_ROOT and runs edge-up.sh and deploy.sh.
EOF
