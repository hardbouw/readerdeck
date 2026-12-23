; ReaderDeck for Windows: the setup program. Built by windows/build.sh with NSIS (runs on a Mac or Linux PC).
;  - Installs for the current user in %LOCALAPPDATA%\Programs\ReaderDeck, so no administrator rights are needed.
;  - Start menu and desktop shortcuts, and an entry in Windows' list of installed apps.
;  - Registers ReaderDeck as a PDF app ("Open with", Settings > Default apps). It does not change the
;    default: only the user can, and the app helps with that (src/ReaderDeck.App/DefaultPdfApp.cs).
;  - Installing over an older version replaces it, also one that was unzipped into the same folder.
;  - Uninstalling removes only the files it installed and every registration.
; Silent: ReaderDeck-<version>-windows-x64-setup.exe /S   and   Uninstall.exe /S
; Needs /DVERSION, /DAPPDIR (published app folder), /DOUTFILE, /DFILES_IN and /DFILES_OUT (made by build.sh).

!ifdef QUICK
SetCompressor zlib
!else
SetCompressor /SOLID lzma
SetCompressorDictSize 64
!endif
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
!include WinVer.nsh
!include FileFunc.nsh

!define APP "ReaderDeck"
!define EXE "ReaderDeck.exe"
!define PROGID "ReaderDeck.pdf"          ; same names as in DefaultPdfApp.cs
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\ReaderDeck"
!define APP_KEY "Software\ReaderDeck"
!define EXPLORER_PDF "Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf"

Name "${APP}"
OutFile "${OUTFILE}"
RequestExecutionLevel user
ManifestDPIAware true
InstallDir "$LOCALAPPDATA\Programs\ReaderDeck"
InstallDirRegKey HKCU "${APP_KEY}" "InstallDir"
BrandingText "ReaderDeck ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey ProductName "${APP}"
VIAddVersionKey ProductVersion "${VERSION}"
VIAddVersionKey FileVersion "${VERSION}"
VIAddVersionKey FileDescription "ReaderDeck setup"
VIAddVersionKey CompanyName "Hardus Bouwer"
VIAddVersionKey LegalCopyright "© 2026 Hardus Bouwer"

!define MUI_ICON "../src/ReaderDeck.App/Assets/ReaderDeck.ico"
!define MUI_UNICON "../src/ReaderDeck.App/Assets/ReaderDeck.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "side.bmp"         ; assets/icon/readerdeck-1024.png on a light blue panel
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "side.bmp"
!define MUI_WELCOMEPAGE_TITLE "Install ReaderDeck ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "ReaderDeck is a fast, minimal PDF reader: view, fill in, sign, mark up and print.$\r$\n$\r$\nIt is installed for you only and needs no administrator rights. Your default PDF app stays as it is until you change it.$\r$\n$\r$\nClick Install to start."
!define MUI_FINISHPAGE_TITLE "ReaderDeck is installed"
!define MUI_FINISHPAGE_TEXT "You'll find it in the Start menu and on the desktop."
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Open ReaderDeck"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Windows keeps the file of a running program open. The user closes ReaderDeck, so nothing unsaved is lost.
!macro WaitUntilClosed
  ${If} ${FileExists} "$INSTDIR\${EXE}"
    ${Do}
      ClearErrors
      FileOpen $0 "$INSTDIR\${EXE}" a
      ${IfNot} ${Errors}
        FileClose $0
        ${ExitDo}
      ${EndIf}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "ReaderDeck is open. Save your work and close it, then click Retry." /SD IDCANCEL IDRETRY +3
      SetErrorLevel 2
      Quit
    ${Loop}
  ${EndIf}
!macroend

!macro TellWindows
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'   ; SHCNE_ASSOCCHANGED
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "ReaderDeck needs 64-bit Windows 10 or 11." /SD IDOK
    SetErrorLevel 3
    Quit
  ${EndIf}
  SetRegView 64
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

Section "ReaderDeck"
  !insertmacro WaitUntilClosed

  ; An installed older version removes its own files first (they may differ from this version's).
  ReadRegStr $R0 HKCU "${UNINSTALL_KEY}" "DisplayVersion"
  ${If} $R0 != ""
  ${AndIf} ${FileExists} "$INSTDIR\Uninstall.exe"
    ExecWait '"$INSTDIR\Uninstall.exe" /S /UPGRADE _?=$INSTDIR'
  ${Else}
    Delete "$INSTDIR\mscordaccore_amd64_amd64_*.dll"   ; an unzipped 1.0.2: the only file whose name changes with .NET
  ${EndIf}

  !include "${FILES_IN}"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateShortcut "$SMPROGRAMS\ReaderDeck.lnk" "$INSTDIR\${EXE}" "" "" "" "" "" "Read, fill and sign PDF files"
  ; On an upgrade, a desktop shortcut the user deleted stays deleted.
  ${If} $R0 == ""
  ${OrIf} ${FileExists} "$DESKTOP\ReaderDeck.lnk"
    CreateShortcut "$DESKTOP\ReaderDeck.lnk" "$INSTDIR\${EXE}" "" "" "" "" "" "Read, fill and sign PDF files"
  ${EndIf}

  WriteRegStr HKCU "${APP_KEY}" "InstallDir" "$INSTDIR"

  ; PDF app: the file type
  WriteRegStr HKCU "Software\Classes\${PROGID}" "" "PDF document"
  WriteRegStr HKCU "Software\Classes\${PROGID}" "FriendlyTypeName" "PDF document"
  WriteRegStr HKCU "Software\Classes\${PROGID}\DefaultIcon" "" '"$INSTDIR\${EXE}",0'
  WriteRegStr HKCU "Software\Classes\${PROGID}\Application" "ApplicationName" "${APP}"
  WriteRegStr HKCU "Software\Classes\${PROGID}\Application" "ApplicationIcon" '"$INSTDIR\${EXE}",0'
  WriteRegStr HKCU "Software\Classes\${PROGID}\Application" "ApplicationCompany" "Hardus Bouwer"
  WriteRegStr HKCU "Software\Classes\${PROGID}\shell\open\command" "" '"$INSTDIR\${EXE}" "%1"'
  WriteRegStr HKCU "Software\Classes\.pdf\OpenWithProgids" "${PROGID}" ""
  ; PDF app: the program, for "Open with > Choose another app"
  WriteRegStr HKCU "Software\Classes\Applications\${EXE}" "FriendlyAppName" "${APP}"
  WriteRegStr HKCU "Software\Classes\Applications\${EXE}\DefaultIcon" "" '"$INSTDIR\${EXE}",0'
  WriteRegStr HKCU "Software\Classes\Applications\${EXE}\SupportedTypes" ".pdf" ""
  WriteRegStr HKCU "Software\Classes\Applications\${EXE}\shell\open\command" "" '"$INSTDIR\${EXE}" "%1"'
  ; PDF app: Settings > Default apps
  WriteRegStr HKCU "${APP_KEY}\Capabilities" "ApplicationName" "${APP}"
  WriteRegStr HKCU "${APP_KEY}\Capabilities" "ApplicationDescription" "A fast, minimal PDF reader: view, fill in, sign, mark up and print."
  WriteRegStr HKCU "${APP_KEY}\Capabilities" "ApplicationIcon" '"$INSTDIR\${EXE}",0'
  WriteRegStr HKCU "${APP_KEY}\Capabilities\FileAssociations" ".pdf" "${PROGID}"
  WriteRegStr HKCU "Software\RegisteredApplications" "${APP}" "${APP_KEY}\Capabilities"
  ; Win+R > ReaderDeck
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\App Paths\${EXE}" "" "$INSTDIR\${EXE}"

  ; Settings > Apps > Installed apps
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" '"$INSTDIR\${EXE}",0'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Hardus Bouwer"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "URLInfoAbout" "https://github.com/hardbouw/readerdeck"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  SectionGetSize 0 $0
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" $0

  !insertmacro TellWindows
SectionEnd

Section "Uninstall"
  !insertmacro WaitUntilClosed
  !include "${FILES_OUT}"

  ; Run by a newer setup: only the files go, it writes the rest again.
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/UPGRADE" $1
  ${If} ${Errors}
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"                       ; stays when the user keeps files of their own in it
    Delete "$SMPROGRAMS\ReaderDeck.lnk"
    Delete "$DESKTOP\ReaderDeck.lnk"

    DeleteRegValue HKCU "Software\RegisteredApplications" "${APP}"
    DeleteRegValue HKCU "Software\Classes\.pdf\OpenWithProgids" "${PROGID}"
    DeleteRegKey HKCU "Software\Classes\${PROGID}"
    DeleteRegKey HKCU "Software\Classes\Applications\${EXE}"
    DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\App Paths\${EXE}"
    DeleteRegKey HKCU "${APP_KEY}"
    DeleteRegKey HKCU "${UNINSTALL_KEY}"

    ; What Windows noted itself about ReaderDeck and PDFs. Its record of the user's own choice of
    ; default app is left alone: Windows ignores it now and asks again at the next PDF.
    DeleteRegValue HKCU "${EXPLORER_PDF}\OpenWithProgids" "${PROGID}"
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts" "${PROGID}_.pdf"
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts" "Applications\${EXE}_.pdf"
    Call un.ForgetOpenWithHistory
    !insertmacro TellWindows

    ${If} ${FileExists} "$APPDATA\ReaderDeck\*.*"
      MessageBox MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2 "Also delete your saved signatures, recent files list and settings?$\r$\n$\r$\nYour PDF files are not touched." /SD IDNO IDNO +2
      RMDir /r "$APPDATA\ReaderDeck"
    ${EndIf}
  ${EndIf}
SectionEnd

; FileExts\.pdf\OpenWithList holds "a"="ReaderDeck.exe", ... and MRUList="ba" with the order of the letters.
Function un.ForgetOpenWithHistory
  StrCpy $0 0
  ${Do}
    ClearErrors
    EnumRegValue $1 HKCU "${EXPLORER_PDF}\OpenWithList" $0
    ${If} ${Errors}
    ${OrIf} $1 == ""
      Return
    ${EndIf}
    ReadRegStr $2 HKCU "${EXPLORER_PDF}\OpenWithList" $1
    ${If} $2 == "${EXE}"
      ${ExitDo}
    ${EndIf}
    IntOp $0 $0 + 1
  ${Loop}
  DeleteRegValue HKCU "${EXPLORER_PDF}\OpenWithList" $1
  ReadRegStr $2 HKCU "${EXPLORER_PDF}\OpenWithList" "MRUList"
  StrCpy $3 ""          ; the list without this letter
  StrCpy $4 0
  ${Do}
    StrCpy $5 $2 1 $4
    ${If} $5 == ""
      ${ExitDo}
    ${EndIf}
    ${If} $5 != $1
      StrCpy $3 "$3$5"
    ${EndIf}
    IntOp $4 $4 + 1
  ${Loop}
  WriteRegStr HKCU "${EXPLORER_PDF}\OpenWithList" "MRUList" $3
FunctionEnd
