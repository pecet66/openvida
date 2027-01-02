@echo off
setlocal
title OpenVIDA OCR Data Indexer
cd /d "%~dp0"

set "INDEXER=%~dp0tools\vida-ocr\VidaOcrIndexer.exe"

if not exist "%INDEXER%" (
    echo [ERROR] VidaOcrIndexer.exe was not found at tools\vida-ocr\.
    echo         Run build.bat first to compile the OCR indexer.
    exit /b 1
)

if "%~1"=="" (
    echo ============================================================
    echo   OpenVIDA OCR Data Indexer
    echo   Extracts the text layer of the EWD wiring-diagram PDFs so
    echo   the MCP tools search_ewd_page_text / get_ewd_page_text can
    echo   search what is printed inside every diagram page.
    echo.
    echo   Other commands: status, index-images --help
    echo ============================================================
    echo.
    "%INDEXER%" index-ewd
) else (
    "%INDEXER%" %*
)

exit /b %ERRORLEVEL%
