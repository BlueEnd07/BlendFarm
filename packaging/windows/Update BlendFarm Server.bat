@echo off
rem Downloads the latest BlendFarm Server from GitHub into THIS folder and starts it.
rem Close the running server window first.
rem No admin rights needed: the exe keeps its path, so the firewall keeps allowing it.
cd /d "%~dp0"
"%~dp0LogicReinc.BlendFarm.Server.exe" --update
