@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
pushd "%~dp0" || exit /b 1
set "out=build\MQVirtualDesktop"
set "offline=src\obj\offline-source"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo 未找到 dotnet，请安装 .NET 10 SDK。
    goto failed
)
if not exist "%offline%\" mkdir "%offline%"
if not exist "%offline%\" goto failed

for %%P in (Client Host) do (
    echo 正在编译 MQVirtualDesktop.%%P ...
    dotnet build "src\MQVirtualDesktop.%%P\MQVirtualDesktop.%%P.csproj" -c Release -o "%out%" "-p:RestoreSources=%CD%\%offline%" -p:NuGetAudit=false -p:DebugType=none -p:DebugSymbols=false
    if errorlevel 1 goto failed
)
for %%F in (MQVirtualDesktop MQVirtualDesktop.Host) do (
    if not exist "%out%\%%F.exe" goto failed
    if not exist "%out%\%%F.dll" goto failed
)
for %%F in (LICENSE 使用说明.md UserGuide.md) do (
    copy /y "%%F" "%out%\%%F" >nul
    if errorlevel 1 goto failed
)
copy /y "CHANGELOG.md" "%out%\版本更新.md" >nul
if errorlevel 1 goto failed
if not exist "%out%\images\" mkdir "%out%\images"
if not exist "%out%\images\" goto failed
for %%F in (fullscreen-zh.jpg zoom-zh.jpg pan-zh.jpg multiwindow-zh.jpg) do (
    copy /y "images\%%F" "%out%\images\%%F" >nul
    if errorlevel 1 goto failed
)
>"%out%\注销桌面.cmd" echo @start "" "%%~dp0MQVirtualDesktop.Host.exe" emergency-signout
if errorlevel 1 goto failed
echo 编译成功，双击以下程序即可运行
echo "%CD%\%out%\MQVirtualDesktop.Host.exe"
popd
pause
exit /b 0

:failed
echo 编译失败，请查看上方错误。如文件被占用，请先关闭正在运行的旧版本。
popd
pause
exit /b 1
