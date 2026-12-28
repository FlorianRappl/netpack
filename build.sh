#!/bin/bash

PID=`./platform.sh`

rm -rf src/NetPack.Cli/bin/Release/net10.0/$PID/publish
dotnet publish -r $PID -c Release -p:DebugType=None -p:DebugSymbols=false src/NetPack.Cli/NetPack.Cli.csproj

rm -rf src/npm/@netpack/$PID/bin
cp -r src/NetPack.Cli/bin/Release/net10.0/$PID/publish/ src/npm/@netpack/$PID/bin

cd src/npm/dev
npm i
npm run build
npm run update-version
cd ../../..
