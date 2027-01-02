@echo off
setlocal
cd /d "%~dp0.." || exit /b 1
set "OUT=%TEMP%\OpenVIDA_OcrIndexTests_%RANDOM%_%RANDOM%.exe"
"%windir%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /target:exe /out:"%OUT%" /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll src\Ocr\OcrStore.cs src\Ocr\PdfTextExtractor.cs tests\OcrIndexTests.cs
if errorlevel 1 goto cleanup
"%OUT%"
:cleanup
set "RESULT=%ERRORLEVEL%"
if exist "%OUT%" del /q "%OUT%"
exit /b %RESULT%
