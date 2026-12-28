#!/bin/bash
set -euo pipefail

# Point the Homebrew cask at the version in the project
# Usage: ./scripts/update-cask.sh
#
# Run this after the GitHub release for that version is published. Homebrew
# downloads the DMG from that release, so a cask pushed before the release
# exists makes every install and upgrade fail with a 404.

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="$SCRIPT_DIR/../ClaudeBattery"
APP_NAME="ClaudeBattery"

# Read version from project
VERSION=$(grep -m1 'MARKETING_VERSION' "$PROJECT_DIR/$APP_NAME.xcodeproj/project.pbxproj" | sed 's/.*= //;s/;//')
DMG_NAME="claude-battery_v${VERSION}.dmg"
DMG_PATH="$SCRIPT_DIR/../downloads/$DMG_NAME"
DOWNLOAD_URL="https://github.com/Reebz/claude-battery/releases/download/v$VERSION/$DMG_NAME"

if [ ! -f "$DMG_PATH" ]; then
  echo "ERROR: $DMG_PATH not found. Run scripts/release.sh first."
  exit 1
fi

# 30 tries, 10 seconds apart
echo "==> Waiting up to 5 minutes for $DOWNLOAD_URL..."
STATUS=""
for _ in {1..30}; do
  STATUS=$(curl -sL -o /dev/null -w '%{http_code}' --max-time 10 "$DOWNLOAD_URL" || true)
  if [ "$STATUS" = "200" ]; then
    break
  fi
  sleep 10
done
if [ "$STATUS" != "200" ]; then
  echo "ERROR: The release download never answered 200 (last answer: $STATUS)."
  echo "The cask was not changed. Publish the GitHub release for v$VERSION, then run this again."
  exit 1
fi

echo "==> Updating Homebrew cask checksum..."
DMG_SHA256=$(shasum -a 256 "$DMG_PATH" | awk '{print $1}')
CASK_FILE="$(brew --repo reebz/claude-battery)/Casks/claude-battery.rb"
if [ -f "$CASK_FILE" ]; then
  git -C "$(dirname "$CASK_FILE")" switch main
  sed -i '' "s/version \".*\"/version \"$VERSION\"/" "$CASK_FILE"
  sed -i '' "s/sha256 \".*\"/sha256 \"$DMG_SHA256\"/" "$CASK_FILE"
  # Commits only if the cask changed, so a run after a failed push still pushes
  (cd "$(dirname "$CASK_FILE")/.." && \
    git add Casks/claude-battery.rb && \
    { git diff --cached --quiet || git commit -m "update claude-battery to v$VERSION"; } && \
    git pull --rebase origin main && \
    git push origin main)
  echo "    Cask updated: $DMG_SHA256"
else
  echo "ERROR: Cask file not found at $CASK_FILE"
  echo "Manually update sha256 to: $DMG_SHA256"
  exit 1
fi
