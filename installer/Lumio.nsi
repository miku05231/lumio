; Lumio 流光 — per-user installer (NSIS 3, Unicode, Simplified Chinese).
;
; Build with tools\build-installer.ps1. The payload is dist\win-x64 made by tools\publish-windows.ps1.
; The install folder is always an application-owned "Lumio" subfolder of the folder the user chose, so that
; uninstalling never touches files the user put somewhere else. Pairing data and settings live outside the install
; folder (%LOCALAPPDATA%\Lumio) and are kept on uninstall unless the user ticks the deletion box.

Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "nsDialogs.nsh"

!ifndef VERSION
  !define VERSION "1.4.1"
!endif
!ifndef OUTFILE
  !define OUTFILE "..\dist\Lumio-${VERSION}-win-x64-setup.exe"
!endif
!ifndef ESTIMATED_KB
  !define ESTIMATED_KB 250000
!endif
!ifndef PAYLOAD
  !define PAYLOAD "..\dist\win-x64"
!endif

!define APPNAME "Lumio 流光"
!define APPEXE "Lumio.exe"
!define REGKEY "Software\Lumio"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Lumio"
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define MARKER ".lumio-install"

Name "${APPNAME}"
Caption "${APPNAME} ${VERSION} 安装程序"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\Lumio"
InstallDirRegKey HKCU "${REGKEY}" "InstallDir"
RequestExecutionLevel user
BrandingText "${APPNAME} ${VERSION}"

!define MUI_ABORTWARNING
!define MUI_ICON "..\windows\Lumio.App\Assets\lumio.ico"
!define MUI_UNICON "..\windows\Lumio.App\Assets\lumio.ico"

!define MUI_WELCOMEPAGE_TITLE "${APPNAME} ${VERSION} 安装向导"
!define MUI_WELCOMEPAGE_TEXT "此向导将在当前用户下安装 ${APPNAME}，不需要管理员权限。$\r$\n$\r$\nLumio 用于在本机与手机、平板或其他电脑之间安全地共享屏幕和声音，并接收对方的操作。$\r$\n$\r$\n点击“下一步”继续。"

!define MUI_COMPONENTSPAGE_SMALLDESC
!define MUI_DIRECTORYPAGE_TEXT_TOP "请选择安装位置。Lumio 会安装到所选文件夹下的 Lumio 子文件夹中（如果所选文件夹本身就叫 Lumio，则直接使用该文件夹）。$\r$\n$\r$\n当前用户需要对该位置有写入权限；安装程序会先试写一次来确认。"

!define MUI_FINISHPAGE_TITLE "${APPNAME} 安装完成"
!define MUI_FINISHPAGE_TEXT "${APPNAME} ${VERSION} 已安装到您的电脑。$\r$\n$\r$\n首次运行时，请在防火墙提示中允许 Lumio 使用网络。"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APPEXE}"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 ${APPNAME}"
!define MUI_FINISHPAGE_NOAUTOCLOSE

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!define MUI_UNCONFIRMPAGE_TEXT_TOP "卸载程序将移除 ${APPNAME} 的程序文件和开始菜单快捷方式，并删除桌面快捷方式（如果存在）。"
!insertmacro MUI_UNPAGE_CONFIRM
UninstPage custom un.DataPage un.DataLeave
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH

!insertmacro MUI_LANGUAGE "SimpChinese"

Var Running
Var Update
Var HadDesktop
Var DeleteCheck
Var DeleteData

; ---------------------------------------------------------------------------------------------------------------
; Installer
; ---------------------------------------------------------------------------------------------------------------

; Is a program called Lumio.exe running? tasklist lists running tasks; find turns a match into exit code 0.
Function CheckRunning
  ; Only of this user: somebody else who is signed in as well has an installation of their own.
  nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${APPEXE}" /FI "USERNAME eq %USERNAME%" /NH | find /I "${APPEXE}"'
  Pop $0
  Pop $1
  ${If} $0 == "0"
    StrCpy $Running "1"
  ${Else}
    StrCpy $Running "0"
  ${EndIf}
FunctionEnd

; An update that cannot be done says nothing in silent mode. The old version opens again and tells what happened.
Function Reopen
  ${If} $Update == "1"
  ${AndIf} ${FileExists} "$INSTDIR\${APPEXE}"
    Exec '"$INSTDIR\${APPEXE}" --update-failed'
  ${EndIf}
FunctionEnd

Function .onInstFailed
  Call Reopen
FunctionEnd

Function .onInit
  SetShellVarContext current
  ; /UPDATE: started by Lumio itself, which is about to end. Wait for that, then install and open the new version.
  StrCpy $Update "0"
  ${GetParameters} $R9
  ClearErrors
  ${GetOptions} $R9 "/UPDATE" $R8
  ${IfNot} ${Errors}
    StrCpy $Update "1"
  ${EndIf}
  StrCpy $HadDesktop "0"
  ${If} ${FileExists} "$DESKTOP\Lumio 流光.lnk"
    StrCpy $HadDesktop "1"
  ${EndIf}
  Call CheckRunning
  ${If} $Update == "1"
    StrCpy $R7 0
    ${DoWhile} $Running == "1"
      ${If} $R7 >= 60
        ${ExitDo}
      ${EndIf}
      Sleep 500
      IntOp $R7 $R7 + 1
      Call CheckRunning
    ${Loop}
  ${EndIf}
  ${If} $Running == "1"
    MessageBox MB_OK|MB_ICONSTOP "${APPNAME} 正在运行，请先退出程序（包括右下角通知区域中的图标），然后再安装或更新。" /SD IDOK
    SetErrorLevel 3
    Call Reopen
    Abort
  ${EndIf}
FunctionEnd

Section "Lumio 流光（必需）" SecMain
  SectionIn RO
  SetShellVarContext current

  ; Keep everything inside an application-owned subfolder: "D:\Apps" becomes "D:\Apps\Lumio".
  ; A path that already ends in \Lumio (the default, or a previous installation read from the registry) stays as it is.
  ${GetFileName} "$INSTDIR" $R0
  ${If} $R0 != "Lumio"
    StrCpy $INSTDIR "$INSTDIR\Lumio"
  ${EndIf}

  ; Update over an existing installation: our own folder is wiped completely so no files of the old version remain.
  ; A non-empty folder that was not made by this installer is refused instead of being deleted.
  ${If} ${FileExists} "$INSTDIR\${MARKER}"
    RMDir /r "$INSTDIR"
  ${ElseIf} ${FileExists} "$INSTDIR\*.*"
    StrCpy $R2 ""
    FindFirst $0 $1 "$INSTDIR\*.*"
    ${Do}
      ${If} $1 == ""
        ${ExitDo}
      ${EndIf}
      ${If} $1 != "."
      ${AndIf} $1 != ".."
        StrCpy $R2 $1
        ${ExitDo}
      ${EndIf}
      FindNext $0 $1
    ${Loop}
    FindClose $0
    ${If} $R2 != ""
      MessageBox MB_OK|MB_ICONSTOP "文件夹$\r$\n$INSTDIR$\r$\n已经存在并包含其他文件，它不是 Lumio 的安装位置。请选择另一个位置。" /SD IDOK
      SetErrorLevel 4
      Abort
    ${EndIf}
  ${EndIf}

  ; Create the folder and prove that it is writable. This is the write test for the folder the user chose.
  ClearErrors
  CreateDirectory "$INSTDIR"
  FileOpen $0 "$INSTDIR\.lumio-write-probe" w
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "无法写入所选文件夹：$\r$\n$INSTDIR$\r$\n$\r$\n请选择其他位置，或确认当前用户对该文件夹有写入权限。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  FileClose $0
  Delete "$INSTDIR\.lumio-write-probe"

  ; Marker: this folder belongs to Lumio and may be replaced by a later installation or removed by the uninstaller. It comes
  ; first, so that an installation that was interrupted can simply be repeated.
  FileOpen $0 "$INSTDIR\${MARKER}" w
  FileWrite $0 "${VERSION}"
  FileClose $0

  ; Program files: the app, the .NET runtime, Windows App SDK, FFmpeg DLLs, the vendor driver package and its licences.
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*.*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Start menu shortcuts (always).
  CreateDirectory "$SMPROGRAMS\Lumio"
  CreateShortcut "$SMPROGRAMS\Lumio\Lumio 流光.lnk" "$INSTDIR\${APPEXE}" "" "$INSTDIR\${APPEXE}" 0
  CreateShortcut "$SMPROGRAMS\Lumio\卸载 Lumio 流光.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe" 0

  ; Registry: our own settings and the per-user entry under "应用和功能".
  WriteRegStr HKCU "${REGKEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${REGKEY}" "Version" "${VERSION}"
  WriteRegStr HKCU "${REGKEY}" "DataDir" "$LOCALAPPDATA\Lumio"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "Lumio"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${APPEXE}"
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "EstimatedSize" ${ESTIMATED_KB}
SectionEnd

Section "创建桌面快捷方式" SecDesktop
  SetShellVarContext current
  ; An update does not bring back a shortcut that somebody has deleted.
  ${If} $Update == "1"
  ${AndIf} $HadDesktop == "0"
    Return
  ${EndIf}
  CreateShortcut "$DESKTOP\Lumio 流光.lnk" "$INSTDIR\${APPEXE}" "" "$INSTDIR\${APPEXE}" 0
SectionEnd

Function .onInstSuccess
  ${If} $Update == "1"
    Exec '"$INSTDIR\${APPEXE}" --updated'
  ${EndIf}
FunctionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecMain} "Lumio 流光 主程序、运行时、FFmpeg 解码库以及可选的虚拟显示驱动包。"
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "在桌面上创建 Lumio 流光 的快捷方式。取消勾选则只在开始菜单创建快捷方式。"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; ---------------------------------------------------------------------------------------------------------------
; Uninstaller
; ---------------------------------------------------------------------------------------------------------------

Function un.CheckRunning
  nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${APPEXE}" /NH | find /I "${APPEXE}"'
  Pop $0
  Pop $1
  ${If} $0 == "0"
    StrCpy $Running "1"
  ${Else}
    StrCpy $Running "0"
  ${EndIf}
FunctionEnd

Function un.onInit
  SetShellVarContext current
  StrCpy $DeleteData "0"
  ; Unattended deletion: Uninstall.exe /S /DELETEAPPDATA removes pairing data and settings without asking.
  ; Without the switch (and without the ticked box) the data is kept.
  StrLen $R7 $CMDLINE
  StrLen $R6 "/DELETEAPPDATA"
  StrCpy $R5 "0"
  ${Do}
    ${If} $R5 >= $R7
      ${ExitDo}
    ${EndIf}
    StrCpy $R4 $CMDLINE $R6 $R5
    ${If} $R4 == "/DELETEAPPDATA"
      StrCpy $DeleteData "1"
      ${ExitDo}
    ${EndIf}
    IntOp $R5 $R5 + 1
  ${Loop}

  Call un.CheckRunning
  ${If} $Running == "1"
    MessageBox MB_OK|MB_ICONSTOP "${APPNAME} 正在运行，请先退出程序（包括右下角通知区域中的图标），然后再卸载。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
FunctionEnd

Function un.DataPage
  !insertmacro MUI_HEADER_TEXT "卸载 ${APPNAME}" "请选择是否删除这台电脑上的配对记录和设置。"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateLabel} 0 0 100% 12u "卸载程序将移除 ${APPNAME} 的程序文件和快捷方式。"
  Pop $0
  ${NSD_CreateLabel} 0 18u 100% 28u "配对记录和设置默认会保留，以后重新安装时可以继续使用；如果不再需要，请在下面勾选删除。"
  Pop $0
  ${NSD_CreateCheckbox} 0 52u 100% 12u "同时删除配对记录和设置（已配对的设备需要重新配对）"
  Pop $DeleteCheck
  ${NSD_Uncheck} $DeleteCheck
  nsDialogs::Show
FunctionEnd

Function un.DataLeave
  ${NSD_GetState} $DeleteCheck $0
  ${If} $0 == ${BST_CHECKED}
    StrCpy $DeleteData "1"
  ${Else}
    StrCpy $DeleteData "0"
  ${EndIf}
FunctionEnd

Section "Uninstall"
  SetShellVarContext current

  ; Pairing data, settings and logs: %LOCALAPPDATA%\Lumio is only removed when the user asked for it
  ; (ticked box, or /DELETEAPPDATA). The installer recorded the data folder when it installed.
  ReadRegStr $R0 HKCU "${REGKEY}" "DataDir"
  ${If} $R0 == ""
    StrCpy $R0 "$LOCALAPPDATA\Lumio"
  ${EndIf}
  ${If} $DeleteData == "1"
    RMDir /r "$R0"
  ${EndIf}

  ; Shortcuts of this user.
  Delete "$DESKTOP\Lumio 流光.lnk"
  Delete "$SMPROGRAMS\Lumio\Lumio 流光.lnk"
  Delete "$SMPROGRAMS\Lumio\卸载 Lumio 流光.lnk"
  RMDir "$SMPROGRAMS\Lumio"

  ; "Start with Windows" value the app may have written for itself.
  DeleteRegValue HKCU "${RUNKEY}" "Lumio"

  ; Our registry entries.
  DeleteRegKey HKCU "${UNINSTKEY}"
  DeleteRegKey HKCU "${REGKEY}"

  ; Our own program folder (the installer only ever writes into an application-owned "Lumio" subfolder).
  RMDir /r "$INSTDIR"
SectionEnd
