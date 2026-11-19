#!/usr/bin/env bash
# Publishes the latest PC Drop build to https://apps.llucgalce.com/PCDrop.ipa
#   1. downloads the newest successful GitHub Actions artifact
#   2. refuses to publish if the IPA contains anything personal
#   3. uploads it to the VPS atomically
# Usage (Git Bash):  bash tools/publish.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="llucgalce04/pcdrop"
GH="/c/Program Files/GitHub CLI/gh.exe"
SSH_KEY="$HOME/.ssh/id_ed25519_claude_vps"
VPS="claude@llucgalce.com"
DEST="/srv/pcdrop/www/PCDrop.ipa"
DIST="$ROOT/dist"

# gh uses the GitHub login Git already has (Git Credential Manager).
GH_TOKEN=$(printf "protocol=https\nhost=github.com\n\n" | GIT_TERMINAL_PROMPT=0 GCM_INTERACTIVE=never git credential fill 2>/dev/null | sed -n 's/^password=//p')
export GH_TOKEN

# The build of the commit we are on (not just "the latest green one", which can lag behind).
HEAD_SHA=$(git -C "$ROOT" rev-parse HEAD)
RUN=$("$GH" run list -R "$REPO" --workflow build.yml --commit "$HEAD_SHA" --status success --limit 1 --json databaseId --jq '.[0].databaseId')
[ -n "$RUN" ] || { echo "La compilación de ${HEAD_SHA:0:7} aún no ha terminado bien"; exit 1; }
echo "Compilación $RUN"

rm -rf "$DIST" && mkdir -p "$DIST"
"$GH" run download "$RUN" -R "$REPO" -n PCDrop-ipa -D "$DIST"
IPA="$DIST/PCDrop.ipa"

# --- Privacy check: nothing about the owner may end up in a public download ---
TOKEN=$(node -e "process.stdout.write(require(process.argv[1]).token)" "$ROOT/pc/config.json")
CHECK="$DIST/check"; mkdir -p "$CHECK"
unzip -q "$IPA" -d "$CHECK"
LEAKS=0
for needle in llucg Lluc Galceran 100.82.14 192.168.1.119 "$TOKEN"; do
  if grep -rqaiF -- "$needle" "$CHECK"; then
    if [ "$needle" = "$TOKEN" ]; then echo "  ✗ contiene el token del PC"; else echo "  ✗ contiene: $needle"; fi
    LEAKS=1
  fi
done
rm -rf "$CHECK"
[ "$LEAKS" = 0 ] || { echo "NO se publica: el IPA lleva datos personales"; exit 1; }
echo "  ✓ sin datos personales"

# --- Upload (temp name + rename, so a download never gets half a file) ---
scp -q -i "$SSH_KEY" -o IdentitiesOnly=yes -o BatchMode=yes "$IPA" "$VPS:$DEST.tmp"
ssh -i "$SSH_KEY" -o IdentitiesOnly=yes -o BatchMode=yes "$VPS" "mv '$DEST.tmp' '$DEST' && chmod 644 '$DEST'"

SIZE=$(curl -sI https://apps.llucgalce.com/PCDrop.ipa | awk 'tolower($1)=="content-length:" {print $2}' | tr -d '\r')
echo "Publicado: https://apps.llucgalce.com/PCDrop.ipa ($SIZE bytes)"
