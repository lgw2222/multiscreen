#!/bin/sh
# Builds MultiScreen.exe against the .NET Framework 4.8 API (needs mono-devel). Run from this folder.
A=/usr/lib/mono/4.8-api
mcs -target:winexe -optimize+ -nostdlib -lib:$A -r:$A/mscorlib.dll -r:$A/System.dll -r:$A/System.Core.dll \
  -r:$A/System.Drawing.dll -r:$A/System.Windows.Forms.dll \
  -resource:remote.html,remote.html -resource:pair.html,pair.html -win32icon:icon.ico -out:../MultiScreen.exe MultiScreen.cs
