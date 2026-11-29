#!/bin/bash
# COU: EODHD end-of-day prices, then announced dividends and splits for held stocks (Corporate actions > Announced).
#   run.sh                       daily run (last 10 days of prices, 60 days of announcements)
#   run.sh --from 2025-11-01     fetch further back
#   run.sh --build ...           rebuild the image first (after an update)
# The API key is in /srv/portfolio/eodhd.env (Prices__Eodhd__ApiKey=..., mode 600, not in git).
# Calls per run: 1 per held stock + 1 for ASX:STW, plus 2 per held stock for announcements.
set -euo pipefail
APP=/srv/portfolio/app
KEYFILE=/srv/portfolio/eodhd.env
IMAGE=cou-price-updater
[ -s "$KEYFILE" ] || { echo "No EODHD key: $KEYFILE is missing" >&2; exit 2; }
if [ "${1:-}" = "--build" ] || ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
  [ "${1:-}" = "--build" ] && shift
  docker build -q -f "$APP/cou/price-updater/Dockerfile" -t "$IMAGE" "$APP" >/dev/null
fi
SA=$(grep -E "^SA_PASSWORD=" "$APP/.env" | cut -d= -f2-)
exec docker run --rm --network app_default --env-file "$KEYFILE" \
  -e "ConnectionStrings__Default=Server=db;Database=PortfolioManager;User Id=sa;Password=$SA;TrustServerCertificate=true" \
  "$IMAGE" "$@"
