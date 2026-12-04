#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

usage() {
  echo "Usage: $0 --bundle <netratel-compose.tar.gz>" >&2
  exit 2
}

bundle=""
while (( $# > 0 )); do
  case "$1" in
    --bundle) bundle="${2:-}"; shift 2 ;;
    *) usage ;;
  esac
done

[[ -s "$bundle" ]] || { echo "Release Compose bundle is missing: $bundle" >&2; exit 1; }
command -v docker >/dev/null 2>&1 || { echo "Docker Compose is required to validate release profiles." >&2; exit 1; }

temporary_dir="$(mktemp -d)"
cleanup() {
  find "$temporary_dir" -depth -delete 2>/dev/null || true
}
trap cleanup EXIT

tar -xzf "$bundle" -C "$temporary_dir"
env_file="$temporary_dir/.env.images.example"
[[ -f "$env_file" ]] || { echo "Release bundle is missing its image environment example." >&2; exit 1; }

compose() {
  env -u OIDC_AUTHORITY -u OIDC_CLIENT_ID -u OIDC_API_SCOPE -u OIDC_API_AUDIENCE \
    -u OIDC_TOKEN_ENDPOINT -u OIDC_ADMIN_GROUP_ID -u OIDC_CLIENT_SECRET \
    OIDC_AUTHORITY="${NETRATEL_VALIDATION_OIDC_AUTHORITY:-}" \
    NETRATEL_API_IMAGE=netratel-api:bundle-validation \
    NETRATEL_WEB_IMAGE=netratel-web:bundle-validation \
    NETRATEL_MIGRATIONS_IMAGE=netratel-migrations:bundle-validation \
    NETRATEL_AGENT_AUTH_PRIVATE_KEY=/dev/null \
    docker compose --project-directory "$temporary_dir" --env-file "$env_file" "$@"
}

assert_api_ping_scope() {
  jq -e '
    .services.api.sysctls["net.ipv4.ping_group_range"] == "1654 1654"
    and .services.api.privileged != true
    and ((.services.api.cap_drop // []) | contains(["NET_RAW"]))
    and ((.services.api.cap_add // []) | contains(["NET_RAW"]) | not)
  ' <<<"$1" >/dev/null || {
    echo "The release API must allow datagram ping for GID 1654 and drop NET_RAW." >&2
    exit 1
  }
}

# Render the extracted archive, including the overlays that configure API.
rendered="$(compose -f "$temporary_dir/compose.images.yaml" config --format json)"
assert_api_ping_scope "$rendered"
jq -e '
  .services.api.restart == "unless-stopped"
  and .services.api.depends_on["volume-init"].condition == "service_completed_successfully"
  and .services["volume-init"].user == "0:0"
  and ([.services.api.volumes[]?.source] | index("web-keys"))
  and ([.services.web.volumes[]?.source] | index("web-keys"))
  and .services.api.environment.Authentication__Oidc__Authority == ""
  and .services.web.environment.Authentication__Oidc__Authority == ""
' <<<"$rendered" >/dev/null || {
  echo "Release PostgreSQL profile does not retain local-first restart, shared-key, and OIDC-optional semantics." >&2
  exit 1
}

local_with_stale_oidc="$(NETRATEL_VALIDATION_OIDC_AUTHORITY='https://unused.example.test' NETRATEL_AUTHENTICATION_MODE=Local \
  compose -f "$temporary_dir/compose.images.yaml" config --format json)"
jq -e '
  .services.api.environment.Authentication__Mode == "Local"
  and .services.web.environment.Authentication__Mode == "Local"
  and .services.api.environment.Authentication__Oidc__Authority == "https://unused.example.test"
' <<<"$local_with_stale_oidc" >/dev/null || {
  echo "Explicit Local mode must reach both hosts even with retained OIDC settings." >&2
  exit 1
}

public_rendered="$(compose -f "$temporary_dir/compose.images.yaml" -f "$temporary_dir/compose.public-https.yaml" config --format json)"
assert_api_ping_scope "$public_rendered"
jq -e '
  .services.api.environment.Bootstrap__AllowedOrigins__0 == "https://netratel.example.com"
  and .services.api.environment.Authentication__Local__AllowInsecureLocalhost == "false"
  and .services.web.environment.Authentication__Local__AllowInsecureLocalhost == "false"
  and .services.web.environment.ForwardedHeaders__KnownProxies__0 == "172.29.20.10"
  and .services.web.environment.DataProtection__ApplicationName == "NetRatel-Keyring"
  and (.services.api.networks | has("public-ingress"))
  and .services.ingress.restart == "unless-stopped"
' <<<"$public_rendered" >/dev/null || {
  echo "Release HTTPS profile does not retain the public origin, trusted proxy, and secure-cookie contract." >&2
  exit 1
}

external_rendered="$(NETRATEL_EXTERNAL_DATABASE_CONNECTION_STRING='Host=external-db;Database=netratel;Username=netratel;Password=validation-only' \
  compose -f "$temporary_dir/compose.images.yaml" -f "$temporary_dir/compose.external-postgres.yaml" config --format json)"
assert_api_ping_scope "$external_rendered"

blank_endpoints="$(NETRATEL_PUBLIC_ORIGIN= NETRATEL_PUBLIC_GATEWAY_ORIGIN= \
  compose -f "$temporary_dir/compose.images.yaml" config --format json)"
jq -e '
  .services.api.environment.Branding__SiteUrl == ""
  and .services.api.environment.Branding__GatewayUrl == ""
  and .services.web.environment.ApiBaseUrl == "http://api:9222"
' <<<"$blank_endpoints" >/dev/null || {
  echo "Optional public endpoints must bind on API and preserve the internal Web API address." >&2
  exit 1
}

prior_endpoints="$(NETRATEL_PUBLIC_ORIGIN= NETRATEL_PUBLIC_GATEWAY_ORIGIN= \
  compose -f "$temporary_dir/compose.images.yaml" -f "$root/tests/compose/prior-release-endpoints.compose.yaml" config --format json)"
prior_oidc_endpoints="$(NETRATEL_PUBLIC_ORIGIN= NETRATEL_PUBLIC_GATEWAY_ORIGIN= \
  NETRATEL_GATEWAY_PROXY_CONFIG_PATH="$root/tests/compose/gateway-proxy.nginx.conf" \
  NETRATEL_PUBLIC_NGINX_CONFIG_PATH="$temporary_dir/nginx.public-https.conf" \
  compose -f "$temporary_dir/compose.images.yaml" -f "$root/tests/compose/prior-release-endpoints.compose.yaml" \
    -f "$root/tests/compose/oidc-smoke.compose.yaml" config --format json)"
for prior_configuration in "$prior_endpoints" "$prior_oidc_endpoints"; do
  jq -e '
    (.services.api.environment | has("Branding__SiteUrl") | not)
    and (.services.api.environment | has("Branding__GatewayUrl") | not)
  ' <<<"$prior_configuration" >/dev/null || {
    echo "Prior-image upgrade seed must not inherit candidate endpoint configuration." >&2
    exit 1
  }
done

echo "Validated local-first Compose profiles from extracted release bundle."
