#!/bin/bash
# Builds iPadCamera.dll. Needs clang++ for Windows, for example from https://github.com/mstorsjo/llvm-mingw
# build.sh [folder that holds clang++]
set -e
cd "$(dirname "$0")"; mkdir -p bin
"${1:+$1/}clang++" -std=c++17 -O2 -Wall -Wno-unknown-pragmas -shared -static -s -o bin/iPadCamera.dll camera.cpp camera.def \
  -lmfplat -lmf -lmfuuid -lole32 -lpropsys -luuid -lksuser
ls -la bin/iPadCamera.dll
