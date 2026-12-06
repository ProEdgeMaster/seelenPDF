@echo off
rem Pede elevacao (UAC) e corre Install-Test.ps1 numa janela que fica aberta.
pwsh -NoProfile -Command "Start-Process pwsh -Verb RunAs -ArgumentList @('-NoProfile','-NoExit','-ExecutionPolicy','Bypass','-File','\"%~dp0Install-Test.ps1\"')"
