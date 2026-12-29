#!/bin/bash
# Runs the tests with simulated hardware. Needs Mono and LIBS, as build.sh does.
set -e
cd "$(dirname "$0")/.."
T=$(mktemp -d); cp $LIBS/*.dll $T/
mcs -sdk:4.7.2 -langversion:7 -main:Tests -out:$T/t.exe -r:System.Windows.Forms,System.Drawing,System.Management,System.Web.Extensions \
  -r:$LIBS/HidSharp.dll,$LIBS/LibreHardwareMonitorLib.dll,$LIBS/Microsoft.Web.WebView2.Core.dll,$LIBS/Microsoft.Web.WebView2.WinForms.dll tests/*.cs src/*.cs
mcs -sdk:4.7.2 -langversion:7 -main:SetupTests -out:$T/s.exe -r:System.Windows.Forms,System.Drawing,System.IO.Compression,System.Xml tests/setup/*.cs setup/Setup.cs
mono $T/s.exe
mono $T/t.exe
