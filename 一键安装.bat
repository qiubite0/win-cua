@echo off
chcp 65001 >nul
title WinCUA 一键安装器
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
pause
