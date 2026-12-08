' USB Net Share - hidden launcher.
' Starts the app with no console window. Asks for administrator rights once
' (a normal Windows consent prompt); everything after that runs silently.
Option Explicit
Dim shell, fso, here, target, args
Set shell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
here = fso.GetParentFolderName(WScript.ScriptFullName)
target = "powershell.exe"
args = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & here & "\UsbNetShare.ps1"" -Action gui"
On Error Resume Next
shell.ShellExecute target, args, here, "runas", 0
If Err.Number <> 0 Then
    ' user declined the consent prompt: still open, just without admin rights
    Err.Clear
    shell.Run target & " " & args, 0, False
End If
