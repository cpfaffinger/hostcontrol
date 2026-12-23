#!/usr/bin/env bash
# Installs or updates the HostControl agent on a Linux host and registers it with a hub.
#
#   curl -fsSL https://HUB/install/agent.sh | HOSTCONTROL_ENROLL_TOKEN=TOKEN bash -s -- --hub https://HUB [options]  # register
#   curl -fsSL https://HUB/install/agent.sh | bash -s -- --hub https://HUB [options]                                 # update, keeps the registration
#
# Options:
#   --token TOKEN                    one-time token from the hub; better passed as $HOSTCONTROL_ENROLL_TOKEN, which
#                                    other users cannot see in "ps". Registers the host again with a new key. Without a
#                                    token an already registered host is updated.
#   --agent-url URL                  new address of the agent (after it was changed in the hub); only without a token,
#                                    which brings the hub's address anyway. Rewrites the vhost for the new name.
#   --tls-cert PATH --tls-key PATH   certificate for the agent's nginx vhost (default: guessed, see below)
#   --allow-from cloudflare|any      who may connect to the vhost (default cloudflare: the agent URL is proxied by
#                                    Cloudflare; use "any" when the hub connects to this host directly)
#   --no-nginx                       do not create an nginx vhost (put your own proxy in front of 127.0.0.1:PORT);
#                                    --nginx takes that back
#   --force                          restart the agent even while it runs jobs (a backup, an update); they are killed
#
# --tls-cert/--tls-key, --allow-from and --no-nginx are remembered in /etc/hostcontrol-agent/install.conf and apply to the
# next runs as well, unless they are given again (delete the file to start over).
#
# What it does (idempotent, safe to run again):
#   1. checks nginx, the certificate and the Cloudflare address list, and that no job is running, before anything is
#      changed or the token is used
#   2. downloads the agent for this architecture from the hub, checks its SHA-256 and that it runs here
#   3. runs `hostcontrol-agent enroll` (with a token) - creates the agent key and registers once
#   4. installs and (re)starts the systemd unit hostcontrol-agent.service
#   5. writes an nginx vhost for the agent URL
#
# Everything runs inside main(), so a download cut off halfway executes nothing.
set -euo pipefail

BIN=/usr/local/bin/hostcontrol-agent
CONF_DIR=/etc/hostcontrol-agent
UNIT=/etc/systemd/system/hostcontrol-agent.service

die() { echo "error: $*" >&2; exit 1; }
say() { echo "==> $*"; }
note() { echo "note: $*" >&2; }

# An option of the last installation, empty when it was not given then.
remembered() { sed -n "s/^$1=//p" "$CONF_DIR/install.conf" 2>/dev/null | tail -n1 || true; }

# Keeps the options of a successful installation. A guessed certificate is not one of them: it is guessed again.
remember() {
  printf 'TLS_CERT=%s\nTLS_KEY=%s\nALLOW_FROM=%s\nNGINX=%s\n' "$@" > "$CONF_DIR/install.conf.new"
  mv -f "$CONF_DIR/install.conf.new" "$CONF_DIR/install.conf"
}

# The agent lists its running jobs in this file. Restarting it kills the programs it has started.
refuse_while_jobs_run() {
  [ "$1" = 0 ] && [ -s "$CONF_DIR/jobs-running" ] && systemctl is-active --quiet hostcontrol-agent || return 0
  rm -f "$BIN.new"
  die "the agent is running jobs: $(paste -sd, "$CONF_DIR/jobs-running") - nothing changed; run this again when they are done, or with --force to abort them"
}

# The host name in an agent URL.
host_of() { printf '%s' "$1" | sed -E 's#^[A-Za-z]+://##; s#[:/].*$##'; }

# Prints the Cloudflare origin certificate of a parent zone, e.g. /etc/ssl/cloudflare/example.com/example.com.crt, without its extension.
guess_certificate() {
  local zone="${1#*.}"
  while [ "$zone" != "${zone#*.}" ]; do
    if [ -r "/etc/ssl/cloudflare/$zone/$zone.crt" ] && [ -r "/etc/ssl/cloudflare/$zone/$zone.key" ]; then
      echo "/etc/ssl/cloudflare/$zone/$zone"
      return
    fi
    zone="${zone#*.}"
  done
}

main() {
  local HUB="" TOKEN="${HOSTCONTROL_ENROLL_TOKEN:-}" NEW_URL="" TLS_CERT="" TLS_KEY="" NGINX="" ALLOW_FROM="" FORCE=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --hub) HUB="${2%/}"; shift 2 ;;
      --token) TOKEN="$2"; shift 2 ;;
      --agent-url) NEW_URL="${2%/}"; shift 2 ;;
      --tls-cert) TLS_CERT="$2"; shift 2 ;;
      --tls-key) TLS_KEY="$2"; shift 2 ;;
      --allow-from) ALLOW_FROM="$2"; shift 2 ;;
      --no-nginx) NGINX=0; shift ;;
      --nginx) NGINX=1; shift ;;
      --force) FORCE=1; shift ;;
      *) die "unknown option $1" ;;
    esac
  done
  [ -n "$HUB" ] || die "usage: agent.sh --hub URL [--token TOKEN] [--agent-url URL] [--tls-cert PATH --tls-key PATH] [--allow-from cloudflare|any] [--no-nginx|--nginx] [--force]"
  case "$ALLOW_FROM" in ""|cloudflare|any) ;; *) die "--allow-from must be cloudflare or any" ;; esac
  [ -z "$TLS_CERT$TLS_KEY" ] || { [ -n "$TLS_CERT" ] && [ -n "$TLS_KEY" ]; } || die "--tls-cert and --tls-key go together"
  if [ -n "$NEW_URL" ]; then
    [ -z "$TOKEN" ] || die "--agent-url only without a token (a registration takes the address from the hub)"
    printf '%s' "$NEW_URL" | grep -qiE '^https?://[A-Za-z0-9.-]+(:[0-9]+)?$' || die "--agent-url must be an http(s) URL without path"
  fi
  [ "$(id -u)" -eq 0 ] || die "run as root"
  command -v curl >/dev/null || die "curl is required"
  command -v docker >/dev/null || echo "warning: docker not found - the agent will report no containers" >&2
  if [ -z "$TOKEN" ] && ! { [ -s "$CONF_DIR/agent.json" ] && [ -s "$CONF_DIR/agent.key" ]; }; then
    die "this host is not registered yet - use the install command from the hub, it carries a token (Server hinzufügen / neu anbinden)"
  fi

  # What the last installation was told and this one is not. The commands the hub shows only know the hub's own settings.
  local old_cert
  old_cert="$(remembered TLS_CERT)"
  if [ -z "$TLS_CERT" ]; then
    TLS_CERT="$old_cert" TLS_KEY="$(remembered TLS_KEY)"
    [ -z "$old_cert" ] || note "using the certificate $old_cert of the last installation"
  elif [ -n "$old_cert" ] && [ "$old_cert" != "$TLS_CERT" ]; then
    note "using the certificate $TLS_CERT from the command line instead of $old_cert of the last installation"
  fi
  ALLOW_FROM="${ALLOW_FROM:-$(remembered ALLOW_FROM)}"
  ALLOW_FROM="${ALLOW_FROM:-cloudflare}"
  NGINX="${NGINX:-$(remembered NGINX)}"
  NGINX="${NGINX:-1}"
  local GIVEN_CERT="$TLS_CERT" GIVEN_KEY="$TLS_KEY"

  local RID
  case "$(uname -m)" in
    x86_64|amd64) RID=linux-x64 ;;
    aarch64|arm64) RID=linux-arm64 ;;
    *) die "unsupported architecture $(uname -m)" ;;
  esac

  # --- checks, before anything is changed --------------------------------------------------------------------
  refuse_while_jobs_run "$FORCE"
  local vhost="" link=""
  if [ "$NGINX" = 1 ]; then
    if ! command -v nginx >/dev/null; then
      note "nginx is not installed - no vhost will be written"
    elif ! systemctl is-active --quiet nginx; then
      note "nginx is installed but not running (another web server?) - no vhost will be written"
    elif grep -qsE '^[[:space:]]*include[[:space:]]+(/etc/nginx/)?sites-enabled/' /etc/nginx/nginx.conf; then
      vhost=/etc/nginx/sites-available/hostcontrol-agent.conf
      link=/etc/nginx/sites-enabled/hostcontrol-agent.conf
    elif grep -qsE '^[[:space:]]*include[[:space:]]+(/etc/nginx/)?conf\.d/' /etc/nginx/nginx.conf; then
      vhost=/etc/nginx/conf.d/hostcontrol-agent.conf   # nginx.org packages have no sites-enabled
    else
      note "/etc/nginx/nginx.conf includes neither sites-enabled/ nor conf.d/ - no vhost will be written"
    fi
    if [ -n "$vhost" ] && [ -n "$TLS_CERT" ]; then
      [ -r "$TLS_CERT" ] && [ -r "$TLS_KEY" ] || die "certificate $TLS_CERT / $TLS_KEY not readable"
    fi
  fi
  # Without a token the address is known already. With one it comes from the hub with the registration, so a missing
  # certificate can only be guessed (and missed) then.
  local url="$NEW_URL"
  [ -n "$TOKEN$url" ] || url="$(sed -n 's/^ *"agentUrl": *"\([^"]*\)".*/\1/p' "$CONF_DIR/agent.json" | head -n1)"
  case "$url" in [hH][tT][tT][pP]://*) vhost="" ;; esac
  if [ -n "$vhost" ] && [ -n "$url" ] && [ -z "$TLS_CERT" ] && [ -z "$(guess_certificate "$(host_of "$url")")" ]; then
    die "no certificate for $(host_of "$url") under /etc/ssl/cloudflare/<zone>/ - nothing changed; pass --tls-cert/--tls-key or --no-nginx"
  fi

  local allow="" cf net
  if [ -n "$vhost" ] && [ "$ALLOW_FROM" = cloudflare ]; then
    if cf="$(curl -fsS --max-time 10 https://api.cloudflare.com/client/v4/ips)"; then
      for net in $(printf '%s' "$cf" | grep -oE '"[0-9a-fA-F:.]+/[0-9]+"' | tr -d '"'); do
        allow="$allow    $net 1;"$'\n'
      done
    fi
    [ -n "$allow" ] || die "cannot fetch the Cloudflare address list (https://api.cloudflare.com/client/v4/ips) - nothing changed; try again later, or pass --allow-from any or --no-nginx"
  fi
  [ -n "$allow" ] || allow="    0.0.0.0/0 1;"$'\n'"    ::/0 1;"$'\n'

  # --- program -------------------------------------------------------------------------------------------------
  say "downloading agent ($RID) from $HUB"
  tmp="$(mktemp -d)"
  trap 'rm -rf "$tmp"' EXIT
  curl -fsSL "$HUB/install/agent/$RID" -o "$tmp/hostcontrol-agent"
  local expected actual
  expected="$(curl -fsSL "$HUB/install/agent/$RID.sha256" | tr -d '[:space:]')"
  actual="$(sha256sum "$tmp/hostcontrol-agent" | cut -d' ' -f1)"
  [ -n "$expected" ] && [ "$expected" = "$actual" ] || die "checksum mismatch (expected $expected, got $actual)"
  install -m 755 "$tmp/hostcontrol-agent" "$BIN.new"
  # Must run here before it replaces the installed one (/tmp may be noexec, so test it next to its target).
  "$BIN.new" version || { rm -f "$BIN.new"; die "the downloaded agent does not run on this host - nothing changed"; }
  refuse_while_jobs_run "$FORCE" # the download took a while
  mv -f "$BIN.new" "$BIN"
  rm -f "$BIN.trial" # of an update the agent installed itself: this program is there to stay

  # --- registration --------------------------------------------------------------------------------------------
  install -d -m 700 "$CONF_DIR"
  local out
  if [ -n "$TOKEN" ]; then
    say "registering with the hub"
    out="$(HOSTCONTROL_ENROLL_TOKEN="$TOKEN" "$BIN" enroll --hub "$HUB" --dir "$CONF_DIR")" || die "enrollment failed"
  else
    say "already registered - keeping the registration (a token registers it again)"
    out="$("$BIN" identity --dir "$CONF_DIR" ${NEW_URL:+--agent-url "$NEW_URL"})" || die "cannot read the registration in $CONF_DIR - use a new install command from the hub"
  fi
  local AGENT_URL PORT NAME
  AGENT_URL="$(printf '%s\n' "$out" | sed -n 's/^AGENT_URL=//p')"
  PORT="$(printf '%s\n' "$out" | sed -n 's/^LISTEN_PORT=//p')"
  NAME="$(printf '%s\n' "$out" | sed -n 's/^SERVER_NAME=//p')"
  [ -n "$AGENT_URL" ] && [ -n "$PORT" ] || die "incomplete registration data"
  say "registered as '$NAME', agent url $AGENT_URL, local port $PORT"

  # --- service -------------------------------------------------------------------------------------------------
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
WorkingDirectory=$CONF_DIR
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

  # --- nginx vhost ---------------------------------------------------------------------------------------------
  local host scheme
  host="$(host_of "$AGENT_URL")"
  scheme="${AGENT_URL%%://*}"
  if [ -z "$vhost" ] || [ "$scheme" != https ]; then
    [ "$NGINX" = 0 ] || note "no nginx vhost written; proxy $AGENT_URL to 127.0.0.1:$PORT yourself"
    remember "$GIVEN_CERT" "$GIVEN_KEY" "$ALLOW_FROM" "$NGINX"
    say "done - check the connection in the hub"
    return
  fi
  local again="(the agent is registered and running; fix this and run the command again without the token, i.e. without HOSTCONTROL_ENROLL_TOKEN=... or --token)"

  if [ -z "$TLS_CERT" ]; then
    local guess
    guess="$(guess_certificate "$host")"
    [ -n "$guess" ] || die "no certificate for $host under /etc/ssl/cloudflare/<zone>/ - pass --tls-cert/--tls-key or --no-nginx $again"
    TLS_CERT="$guess.crt" TLS_KEY="$guess.key"
  fi

  # "http2 on;" exists since nginx 1.25.1; older ones (e.g. Debian 12) want it on the listen line.
  local nginx_version listen_http2 http2_line listen6=""
  nginx_version="$(nginx -v 2>&1 | sed -n 's#.*nginx/\([0-9][0-9.]*\).*#\1#p')"
  if [ -n "$nginx_version" ] && [ "$(printf '%s\n' 1.25.1 "$nginx_version" | sort -V | head -n1)" = 1.25.1 ]; then
    listen_http2="" http2_line="    http2 on;"
  else
    listen_http2=" http2" http2_line=""
  fi
  # "listen [::]" fails on hosts with IPv6 switched off.
  [ -e /proc/net/if_inet6 ] && listen6="    listen [::]:443 ssl$listen_http2;"

  say "writing nginx vhost $vhost for $host"
  local backup=""
  [ -f "$vhost" ] && { backup="$tmp/vhost.old"; cp "$vhost" "$backup"; }
  cat > "$vhost" <<EOF
# HostControl agent - written by agent.sh, rewritten on every install.
geo \$realip_remote_addr \$hostcontrol_agent_allowed {
    default 0;
$allow}

server {
    listen 443 ssl$listen_http2;
$listen6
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
  [ -z "$link" ] || ln -sf "$vhost" "$link"
  if nginx -t 2>"$tmp/nginx.err"; then
    systemctl reload nginx || die "nginx reload failed $again"
    say "nginx reloaded"
  else
    cat "$tmp/nginx.err" >&2
    if [ -n "$backup" ]; then cp "$backup" "$vhost"; else rm -f "$vhost"; [ -z "$link" ] || rm -f "$link"; fi
    die "nginx -t failed, previous state restored $again"
  fi
  remember "$GIVEN_CERT" "$GIVEN_KEY" "$ALLOW_FROM" "$NGINX"

  say "done - check the connection in the hub"
}

main "$@"
