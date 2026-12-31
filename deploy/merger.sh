#!/bin/sh
set -eu
umask 077
for file in 'h3hota HD.exe' 'HeroesPost.Native.dll' 'version.dll' 'HD_HOTA.dll'; do
    test -f "/install/$file" || { echo "Missing /install/$file in the patched game directory" >&2; exit 1; }
done
# HotA asks Winsock to resolve its own hostname during setup.
getent hosts "$(hostname)" >/dev/null || { echo "The merger needs a resolvable container hostname" >&2; exit 1; }
export WINEPREFIX=/home/app/prefix DISPLAY=:97
mkdir -p "$WINEPREFIX"
Xvfb "$DISPLAY" -screen 0 1280x800x24 -nolisten tcp &
# Create the dedicated prefix before setting the unattended battle option.
wineboot --init || test -f "$WINEPREFIX/system.reg"
case "${Merger__AutoCombat:-false}" in
  true|True|TRUE) quick=1 ;;
  *) quick=0 ;;
esac
wine reg add 'HKLM\Software\New World Computing\Heroes of Might and Magic® III\1.0' /v 'Quick Combat' /t REG_DWORD /d "$quick" /f
wine reg add 'HKCU\Software\Wine\Drivers' /v Audio /d '' /f
# Wine maps Unix paths through Z:, whose root is a reparse point. Keep the
# journal on C: so the adapter's normal parent-directory checks still apply.
export Merger__Game="$WINEPREFIX/drive_c/HotA"
mkdir -p "$Merger__Game"
cp -R /install/. "$Merger__Game/"
chmod -R u+rwX "$Merger__Game"
cd "$Merger__Game"
sed -i 's/^AutoUpdate=true/AutoUpdate=false/' HotA_Setup.ini
sed -i -e 's/<Update.CheckAtStart> = 1/<Update.CheckAtStart> = 0/' -e "s/<Quick Combat> = [01]/<Quick Combat> = $quick/" _HD3_Data/Settings/hota.ini
cd /app
exec dotnet HeroesLobby.Server.dll
