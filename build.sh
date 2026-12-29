#!/bin/bash
# Builds TermoGauge on Linux with the Mono C# compiler. LIBS holds the third-party DLLs.
set -e
cd "$(dirname "$0")"
LIBS=${LIBS:?Set LIBS to the folder with the third-party DLLs}
OUT=dist/TermoGauge
rm -rf dist && mkdir -p $OUT/lib
google-chrome --headless --no-sandbox --disable-gpu --hide-scrollbars --default-background-color=00000000 --window-size=256,256 --screenshot=/tmp/icon.png "file://$PWD/src/icon.svg" >/dev/null 2>&1
convert /tmp/icon.png -define icon:auto-resize=256,48,32,16 /tmp/app.ico
python3 src/make_res.py src/app.manifest /tmp/app.ico /tmp/app.res
mcs -sdk:4.7.2 -langversion:7 -warn:4 -optimize -target:winexe -platform:x64 -win32res:/tmp/app.res -out:$OUT/TermoGauge.exe \
  -r:System.Windows.Forms -r:System.Drawing -r:System.Management -r:System.Web.Extensions \
  -r:$LIBS/HidSharp.dll -r:$LIBS/LibreHardwareMonitorLib.dll -r:$LIBS/Microsoft.Web.WebView2.Core.dll -r:$LIBS/Microsoft.Web.WebView2.WinForms.dll src/*.cs
cp $LIBS/*.dll $OUT/lib/
cp -r ui $OUT/ui
cp LICENSE $OUT/LICENSE.txt
cp THIRD-PARTY-NOTICES.md $OUT/THIRD-PARTY-NOTICES.txt

# The installer: the same code without the program inside is the uninstaller.
python3 src/make_res.py setup/setup.manifest /tmp/app.ico /tmp/setup.res
python3 src/make_res.py setup/open.manifest /tmp/app.ico /tmp/open.res
SETUP="mcs -sdk:4.7.2 -langversion:7 -optimize -target:winexe -r:System.Windows.Forms,System.Drawing,System.IO.Compression"
mcs -sdk:4.7.2 -langversion:7 -optimize -target:winexe -win32res:/tmp/open.res -out:$OUT/TermoGauge.Open.exe setup/Open.cs
$SETUP -win32res:/tmp/setup.res -out:$OUT/Uninstall.exe setup/Setup.cs
(cd $OUT && rm -f ../payload.zip && zip -qr ../payload.zip .)
$SETUP -win32res:/tmp/setup.res -resource:dist/payload.zip,payload.zip -resource:setup/banner.png,banner.png -out:dist/TermoGauge_Setup.exe setup/Setup.cs
