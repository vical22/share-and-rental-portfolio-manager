#!/bin/bash
# Weekly US listings into the portfolio manager (cron /etc/cron.d/portfolio-jobs). Emails chris@ if it fails.
cd /srv/portfolio/app || exit 1
LOG=/srv/portfolio/us_listings.log
if out=$(python3 cou/us-listings/us_listings.py 2>&1); then
  echo "$(date "+%F %T") OK $(echo "$out" | head -1)" >> "$LOG"
else
  echo "$(date "+%F %T") FAILED $(echo "$out" | tail -2 | tr "\n" " ")" >> "$LOG"
  key=$(cat /srv/docuseal/.smtp2go_key 2>/dev/null) && curl -s -m 60 -X POST https://api.smtp2go.com/v3/email/send -H "Content-Type: application/json" -H "X-Smtp2go-Api-Key: $key" \
    -d "{\"sender\":\"COU Business Advisors <sign@couadvisory.com.au>\",\"to\":[\"chris@couadvisory.com.au\"],\"subject\":\"US listings load FAILED (cou-server)\",\"text_body\":\"See $LOG on cou-server. Imports still work; US trades fall back to NASDAQ with a note.\"}" >/dev/null
  exit 1
fi
