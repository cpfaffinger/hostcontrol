#!/usr/bin/env bash
# Installs or updates the HostControl agent on a Linux host and registers it with a hub.
#
#   curl -fsSL https://HUB/install/agent.sh | bash -s -- --hub https://HUB --token TOKEN [options]
#
# Options:
#   --tls-cert PATH --tls-key PATH   certificate for the agent's nginx vhost (default: guessed, see below)
#   --no-nginx                       do not create an nginx vhost (put your own proxy in front of 127.0.0.1:PORT)
#
# What it does (idempotent, safe to run again with a new token):
#   1. downloads the agent for this architecture from the hub and checks its SHA-256
#   2. runs `hostcontrol-agent enroll` (creates the agent key, registers once with the token)
#   3. installs and (re)starts the systemd unit hostcontrol-agent.service
#   4. writes an nginx vhost for the agent URL that only accepts Cloudflare addresses (if the list can be fetched)
set -euo pipefail

HUB="" TOKEN="" TLS_CERT="" TLS_KEY="" NGINX=1
BIN=/usr/local/bin/hostcontrol-agent
CONF_DIR=/etc/hostcontrol-agent
UNIT=/etc/systemd/system/hostcontrol-agent.service
VHOST=/etc/nginx/sites-available/hostcontrol-agent.conf

die() { echo "error: $*" >&2; exit 1; }
say() { echo "==> $*"; }

while [ $# -gt 0 ]; do
  case "$1" in
    --hub) HUB="${2%/}"; shift 2 ;;
    --token) TOKEN="$2"; shift 2 ;;
    --tls-cert) TLS_CERT="$2"; shift 2 ;;
    --tls-key) TLS_KEY="$2"; shift 2 ;;
    --no-nginx) NGINX=0; shift ;;
    *) die "unknown option $1" ;;
  esac
done
[ -n "$HUB" ] && [ -n "$TOKEN" ] || die "usage: agent.sh --hub URL --token TOKEN [--tls-cert PATH --tls-key PATH] [--no-nginx]"
[ "$(id -u)" -eq 0 ] || die "run as root"
command -v curl >/dev/null || die "curl is required"
command -v docker >/dev/null || echo "warning: docker not found - the agent will report no containers" >&2

case "$(uname -m)" in
  x86_64|amd64) RID=linux-x64 ;;
  aarch64|arm64) RID=linux-arm64 ;;
  *) die "unsupported architecture $(uname -m)" ;;
esac

say "downloading agent ($RID) from $HUB"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
curl -fsSL "$HUB/install/agent/$RID" -o "$tmp/hostcontrol-agent"
expected="$(curl -fsSL "$HUB/install/agent/$RID.sha256" | tr -d '[:space:]')"
actual="$(sha256sum "$tmp/hostcontrol-agent" | cut -d' ' -f1)"
[ -n "$expected" ] && [ "$expected" = "$actual" ] || die "checksum mismatch (expected $expected, got $actual)"
install -m 755 "$tmp/hostcontrol-agent" "$BIN.new"
mv -f "$BIN.new" "$BIN"
"$BIN" version

say "registering with the hub"
install -d -m 700 "$CONF_DIR"
out="$("$BIN" enroll --hub "$HUB" --token "$TOKEN" --dir "$CONF_DIR")" || die "enrollment failed"
AGENT_URL="$(printf '%s\n' "$out" | sed -n 's/^AGENT_URL=//p')"
PORT="$(printf '%s\n' "$out" | sed -n 's/^LISTEN_PORT=//p')"
NAME="$(printf '%s\n' "$out" | sed -n 's/^SERVER_NAME=//p')"
[ -n "$AGENT_URL" ] && [ -n "$PORT" ] || die "incomplete answer from enroll"
say "registered as '$NAME', agent url $AGENT_URL, local port $PORT"

say "installing systemd unit"
cat > "$UNIT.new" <<EOF
[Unit]
Description=HostControl agent
Documentation=https://github.com/cpfaffinger/hostcontrol
After=network-online.target docker.service
Wants=network-online.target

[Service]
Type=simple
ExecStart=$BIN serve
Environment=HOSTCONTROL_AGENT_DIR=$CONF_DIR
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
EOF
mv -f "$UNIT.new" "$UNIT"
systemctl daemon-reload
systemctl enable --quiet hostcontrol-agent
systemctl restart hostcontrol-agent

for _ in $(seq 1 20); do
  curl -fsS "http://127.0.0.1:$PORT/healthz" >/dev/null 2>&1 && break
  sleep 1
done
curl -fsS "http://127.0.0.1:$PORT/healthz" >/dev/null 2>&1 || { journalctl -u hostcontrol-agent -n 30 --no-pager; die "agent does not answer on 127.0.0.1:$PORT"; }
say "agent running on 127.0.0.1:$PORT"

host="$(printf '%s' "$AGENT_URL" | sed -E 's#^[a-z]+://##; s#[:/].*$##')"
scheme="${AGENT_URL%%://*}"
if [ "$NGINX" = 1 ] && [ "$scheme" = https ] && command -v nginx >/dev/null; then
  if [ -z "$TLS_CERT" ]; then
    # Guess: Cloudflare origin certificate for the parent zone, e.g. /etc/ssl/cloudflare/example.com/example.com.crt
    zone="${host#*.}"
    TLS_CERT="/etc/ssl/cloudflare/$zone/$zone.crt"
    TLS_KEY="/etc/ssl/cloudflare/$zone/$zone.key"
  fi
  [ -r "$TLS_CERT" ] && [ -r "$TLS_KEY" ] || die "certificate $TLS_CERT / $TLS_KEY not found - pass --tls-cert/--tls-key or --no-nginx"

  allow=""
  if cf="$(curl -fsS --max-time 10 https://api.cloudflare.com/client/v4/ips)"; then
    for net in $(printf '%s' "$cf" | grep -oE '"[0-9a-fA-F:.]+/[0-9]+"' | tr -d '"'); do
      allow="$allow    $net 1;"$'\n'
    done
  fi
  if [ -z "$allow" ]; then
    echo "warning: could not fetch the Cloudflare address list - the vhost accepts all addresses (requests are still signed)" >&2
    allow="    0.0.0.0/0 1;"$'\n'"    ::/0 1;"$'\n'
  fi

  # "http2 on;" exists since nginx 1.25.1; older ones (e.g. Debian 12) want it on the listen line.
  nginx_version="$(nginx -v 2>&1 | sed -n 's#.*nginx/\([0-9][0-9.]*\).*#\1#p')"
  if [ -n "$nginx_version" ] && [ "$(printf '%s\n' 1.25.1 "$nginx_version" | sort -V | head -n1)" = 1.25.1 ]; then
    listen_http2="" http2_line="    http2 on;"
  else
    listen_http2=" http2" http2_line=""
  fi

  say "writing nginx vhost for $host"
  backup=""
  [ -f "$VHOST" ] && { backup="$tmp/vhost.old"; cp "$VHOST" "$backup"; }
  cat > "$VHOST" <<EOF
# HostControl agent - written by agent.sh, rewritten on every install.
geo \$realip_remote_addr \$hostcontrol_agent_allowed {
    default 0;
$allow}

server {
    listen 443 ssl$listen_http2;
    listen [::]:443 ssl$listen_http2;
$http2_line
    server_name $host;

    ssl_certificate $TLS_CERT;
    ssl_certificate_key $TLS_KEY;

    access_log /var/log/nginx/hostcontrol-agent.access.log;
    error_log /var/log/nginx/hostcontrol-agent.error.log;

    client_max_body_size 1m;

    location / {
        if (\$hostcontrol_agent_allowed = 0) { return 403; }
        proxy_pass http://127.0.0.1:$PORT;
        proxy_set_header Host \$host;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_http_version 1.1;
        proxy_read_timeout 95s;
        proxy_buffering off;
    }
}
EOF
  ln -sf "$VHOST" /etc/nginx/sites-enabled/hostcontrol-agent.conf
  if nginx -t 2>"$tmp/nginx.err"; then
    systemctl reload nginx
    say "nginx reloaded"
  else
    cat "$tmp/nginx.err" >&2
    if [ -n "$backup" ]; then cp "$backup" "$VHOST"; else rm -f "$VHOST" /etc/nginx/sites-enabled/hostcontrol-agent.conf; fi
    die "nginx -t failed, previous state restored"
  fi
elif [ "$NGINX" = 1 ]; then
  echo "note: no nginx vhost written (agent url is not https or nginx is missing); proxy $AGENT_URL to 127.0.0.1:$PORT yourself" >&2
fi

say "done - check the connection in the hub"
