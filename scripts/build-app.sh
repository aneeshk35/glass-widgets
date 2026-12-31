#!/bin/zsh
# Builds "build/Glass Widgets.app".
#   --run      (re)launch the built app from build/
#   --install  copy it to ~/Applications, replacing the old copy, and launch it from there
#   --native   build for this Mac's architecture only (faster; the default is universal)
# Set GLASS_SIGN_IDENTITY to sign with a real certificate (see "Signing" below).
set -euo pipefail
cd "$(dirname "$0")/.."

RUN=0 INSTALL=0 NATIVE_ONLY=0
for arg in "$@"; do
  case $arg in
    --run) RUN=1 ;;
    --install) INSTALL=1 ;;
    --native) NATIVE_ONLY=1 ;;
    *) echo "usage: $0 [--native] [--run | --install]" >&2; exit 2 ;;
  esac
done

mkdir -p build

# Universal (Apple Silicon + Intel): each architecture is built on its own and joined with lipo.
# This works with Command Line Tools alone (`swift build --arch a --arch b` needs full Xcode).
# If the other architecture can't be built here, it falls back to this Mac's and says so.
NATIVE=$(uname -m)
OTHER=$([[ $NATIVE == arm64 ]] && echo x86_64 || echo arm64)
# Each architecture gets its own build folder: Swift 6.4 puts both in the same one otherwise.
build_arch() {
  swift build -c release --triple "$1-apple-macosx14.0" --scratch-path ".build/release-$1" "${@:2}"
}
if (( NATIVE_ONLY )); then
  build_arch "$NATIVE"
  BIN="$(build_arch "$NATIVE" --show-bin-path)/GlassWidgets"
else
  # Side by side, each in its own folder.
  build_arch "$OTHER" > build/other-arch-build.log 2>&1 &
  OTHER_PID=$!
  build_arch "$NATIVE" || { kill $OTHER_PID 2>/dev/null; exit 1; }
  if wait $OTHER_PID; then
    rm -f build/other-arch-build.log
    BIN=build/GlassWidgets-universal
    lipo -create -output "$BIN" \
      "$(build_arch "$NATIVE" --show-bin-path)/GlassWidgets" \
      "$(build_arch "$OTHER" --show-bin-path)/GlassWidgets"
  else
    echo "Couldn't build for $OTHER here (details in build/other-arch-build.log). Building for $NATIVE only."
    BIN="$(build_arch "$NATIVE" --show-bin-path)/GlassWidgets"
  fi
fi
[[ -x $BIN ]] || { echo "Built binary not found at $BIN" >&2; exit 1; }

# Put together and signed in a temporary folder: where iCloud syncs the project (Desktop, Documents), it
# marks app folders as they appear, and codesign refuses anything with such marks.
OUT="build/Glass Widgets.app"
WORK=$(mktemp -d "${TMPDIR:-/tmp}/glass-widgets-build.XXXXXX")
trap 'rm -rf "$WORK"' EXIT
APP="$WORK/Glass Widgets.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/GlassWidgets"
cp Resources/Info.plist "$APP/Contents/Info.plist"
if [[ -f Resources/AppIcon.icns ]]; then
  cp Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
fi
cp -R extension "$APP/Contents/Resources/extension"
cp -R shell "$APP/Contents/Resources/shell"
BUNDLE_ID=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$APP/Contents/Info.plist")

# Signing. An ad-hoc signature ("-") changes with every build, so macOS treats each rebuild as a
# new app and forgets its Accessibility permission. Signing with a stable identity keeps it, even
# a self-made one: Keychain Access > Certificate Assistant > Create a Certificate, name it
# "Glass Widgets Dev", type "Code Signing", then GLASS_SIGN_IDENTITY="Glass Widgets Dev".
# Developer ID identities also get the hardened runtime and a timestamp, which notarization needs.

# Quiet unless it fails (it always notes that it replaced the linker's signature).
sign() {
  local out
  out=$(codesign --force "$@" "$APP" 2>&1) || { print -r -- "$out" >&2; return 1; }
}
IDENTITY=${GLASS_SIGN_IDENTITY:-}
# A local signing certificate, if this Mac has one, keeps permissions across rebuilds by default.
LOCAL_IDENTITY="Glass Widgets Local Signing"
if [[ -z $IDENTITY ]] && security find-identity -p codesigning 2>/dev/null | grep -qF -- "\"$LOCAL_IDENTITY\""; then
  IDENTITY=$LOCAL_IDENTITY
fi
IDENTITY_LINE=""
if [[ -n $IDENTITY ]]; then
  IDENTITY_LINE=$(security find-identity -v -p codesigning 2>/dev/null | grep -F -- "$IDENTITY" || true)
fi
if [[ -z $IDENTITY ]]; then
  sign --sign -
  SIGNED="ad-hoc (Accessibility permission resets on each rebuild)"
elif [[ $IDENTITY_LINE == *"Developer ID Application"* ]]; then
  # Under the hardened runtime, Music, calendars, reminders and location need these entitlements.
  ENTITLEMENTS=build/GlassWidgets.entitlements
  cat > "$ENTITLEMENTS" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>com.apple.security.automation.apple-events</key>
    <true/>
    <key>com.apple.security.personal-information.calendars</key>
    <true/>
    <key>com.apple.security.personal-information.location</key>
    <true/>
</dict>
</plist>
PLIST
  sign --options runtime --timestamp --entitlements "$ENTITLEMENTS" --sign "$IDENTITY"
  SIGNED="Developer ID, hardened runtime"
else
  sign --sign "$IDENTITY"
  SIGNED="\"$IDENTITY\""
fi
codesign --verify --strict "$APP"

echo "Built Glass Widgets.app ($(lipo -archs "$APP/Contents/MacOS/GlassWidgets"), signed $SIGNED)"

# Quits running copies of the bundled app (this user's only), but not debug builds in .build/.
# The app treats SIGTERM as a normal quit (it switches browsers' accessibility mode back and removes
# api.json before exiting), so this is a polite request; only a copy that hasn't quit after 5
# seconds is killed outright. (An Apple Event "quit" would need Automation permission for the terminal.)
quit_running() {
  local pattern="/Glass Widgets\.app/Contents/MacOS/GlassWidgets"
  pkill -TERM -U "$(id -u)" -f "$pattern" 2>/dev/null || true
  for i in {1..50}; do
    pgrep -U "$(id -u)" -f "$pattern" >/dev/null || return 0
    sleep 0.1
  done
  pkill -KILL -U "$(id -u)" -f "$pattern" 2>/dev/null || true
  sleep 0.2
}

if (( INSTALL )); then
  DEST="$HOME/Applications/Glass Widgets.app"
  STAGE="$HOME/Applications/.Glass Widgets.app.installing"
  mkdir -p "$HOME/Applications"
  # Copy first, so a failed copy leaves the old app in place.
  rm -rf "$STAGE"
  ditto "$APP" "$STAGE"
  quit_running
  rm -rf "$DEST"
  mv "$STAGE" "$DEST"
  echo "Installed $DEST ($BUNDLE_ID)"
  # A copy from an earlier build would show up as a second Glass Widgets in Spotlight and Launchpad.
  /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -u "$PWD/$OUT" 2>/dev/null || true
  rm -rf "$OUT"
  # GLASS_NO_LAUNCH=1: install without starting it (start it from Finder or Spotlight).
  # GLASS_QUIET=1: start it in the background without opening its window.
  if [[ -n ${GLASS_QUIET:-} ]]; then open -g "$DEST" --args --quiet
  elif [[ -z ${GLASS_NO_LAUNCH:-} ]]; then open "$DEST"; fi
else
  if (( RUN )); then quit_running; fi
  rm -rf "$OUT"
  ditto "$APP" "$OUT"
  if (( RUN )); then open "$OUT"; fi
fi
