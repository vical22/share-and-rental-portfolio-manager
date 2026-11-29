#!/bin/bash
# Update the portfolio manager on cou-server to the original project's latest version, keeping COU's changes.
#   /srv/portfolio/app/cou/update.sh            fetch, merge, test, rebuild, check
#   /srv/portfolio/app/cou/update.sh --check    only show how many new changes the original has
# COU changes live only in new files (docker-compose.cou.yml, cou/), so merges don't conflict. What CAN break is
# the RBA loader if the original changes how it stores exchange rates; the checks below stop before rebuilding then.
# Undo after a bad update: git reset --hard ORIG_HEAD && docker compose up -d --build
#   (and, if the update changed the database, restore last night's backup: see cou/README.md).
set -euo pipefail
cd /srv/portfolio/app
say() { echo "== $*"; }

[ -z "$(git status --porcelain --untracked-files=no)" ] || { echo "Uncommitted changes to tracked files; commit or undo them first."; exit 1; }
[ "$(git branch --show-current)" = cou ] || { echo "Not on the cou branch."; exit 1; }
git fetch -q upstream
NEW=$(git rev-list --count HEAD..upstream/main)
say "the original has $NEW new change(s)"
git log --oneline --no-merges HEAD..upstream/main | head -15
[ "${1:-}" = "--check" ] && exit 0
[ "$NEW" -gt 0 ] || exit 0

say "backing up the database first"
sudo /srv/backup/i5_backup.sh && sudo tail -1 /srv/backup/backup.log

say "merging"
if ! git merge --no-edit upstream/main; then
  git merge --abort
  echo "Merge conflict (unexpected: COU only adds files). Nothing changed. Ask for help."; exit 1
fi

say "checking the RBA loader still fits the app"
python3 -m unittest -q cou/rba-fx/test_rba_fx.py
problems=""
grep -q 'portfolioCurrency}/{foreign}' src/PortfolioManager.Core/Prices/FxRates.cs \
  || problems="$problems\n - FxRates.cs no longer reads 'AUD/USD' style pairs for trades"
grep -q 'toCurrency + fromCurrency' src/PortfolioManager.Core/Performance/PerformanceCalculator.cs \
  || problems="$problems\n - PerformanceCalculator.cs no longer reads inverse FX pairs for valuations"
grep -rqi 'PROCEDURE \[dbo\]\.\[uspUploadSharePrice\]' Database/CreateDatabase.sql \
  || problems="$problems\n - uspUploadSharePrice is gone from CreateDatabase.sql"
if grep -rli 'uspUploadSharePrice' Database/Migrations/ >/dev/null 2>&1; then
  problems="$problems\n - a migration changes uspUploadSharePrice: check its parameters still match rba_fx.py"
fi
[ "$(sha256sum Dockerfile | cut -c1-16)" = "$(grep -oE 'sha256 prefix [0-9a-f]{16}' cou/Dockerfile | cut -d' ' -f3)" ] \
  || problems="$problems\n - the original Dockerfile changed: bring cou/Dockerfile in line with it, then update its sha256 prefix line"
grep -q 'pm-topbar' src/PortfolioManager.Web/Pages/Shared/_MainMenu.cshtml \
  || echo "note: the menu bar no longer has class pm-topbar, so cou/branding/brand.css may need its menu bar rule updated"
docker compose config --services | grep -qx db  || problems="$problems\n - the database service is no longer called 'db'"
docker compose config --services | grep -qx web || problems="$problems\n - the website service is no longer called 'web'"
if [ -n "$problems" ]; then
  printf "STOPPED before rebuilding. The merge is done but the site still runs the old version.%b\n" "$problems"
  echo "Undo the merge with: git reset --hard ORIG_HEAD"; exit 1
fi

say "rebuilding and restarting (migrations run automatically)"
docker compose up -d --build 2>&1 | tail -3
for i in $(seq 1 60); do
  [ "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:8080/Account/Login)" = 200 ] && break; sleep 3
done
[ "$(docker compose ps -a db-init --format '{{.ExitCode}}')" = 0 ] || { echo "Database migrations failed: docker compose logs db-init"; exit 1; }
[ "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:8080/Account/Login)" = 200 ] || { echo "Site not answering after the update: docker compose logs web"; exit 1; }

say "re-loading the last week of RBA rates through the new version"
python3 cou/rba-fx/rba_fx.py --days 7 | tail -1

say "done: now on $(git log -1 --format='%h %ad %s' --date=short)"
echo "Push the merged cou branch to GitHub from the PC when convenient (see cou/README.md)."
