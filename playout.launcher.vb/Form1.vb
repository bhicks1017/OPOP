Imports System
Imports System.Diagnostics
Imports System.IO
Imports System.Windows.Forms

Public Class Form1
    Inherits Form

    Private txtLog As TextBox
    Private btnStart As Button
    Private serverProc As Process

    Public Sub New()
        Me.Text = "OPOP Launcher (VB Debug)"
        Me.Width = 800
        Me.Height = 600

        txtLog = New TextBox()
        txtLog.Multiline = True
        txtLog.ScrollBars = ScrollBars.Both
        txtLog.ReadOnly = True
        txtLog.WordWrap = False
        txtLog.Dock = DockStyle.Fill

        btnStart = New Button()
        btnStart.Text = "Start Server (Debug)"
        btnStart.Dock = DockStyle.Top
        AddHandler btnStart.Click, AddressOf btnStart_Click

        Me.Controls.Add(txtLog)
        Me.Controls.Add(btnStart)
    End Sub

    Private Sub btnStart_Click(sender As Object, e As EventArgs)
        If serverProc IsNot Nothing AndAlso Not serverProc.HasExited Then
            AppendLog("Server already running.")
            Return
        End If

        ' Try to find the server exe in expected debug output
        Dim exePath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..\..\..\playout.server\bin\Debug\net8.0-windows\OPOP.Server.exe"))
        If Not File.Exists(exePath) Then
            AppendLog("Server exe not found at: " & exePath)
            AppendLog("Build the playout.server project first (Debug).")
            Return
        End If

        Dim psi As New ProcessStartInfo()
        psi.FileName = exePath
        psi.WorkingDirectory = Path.GetDirectoryName(exePath)
        psi.UseShellExecute = False
        psi.RedirectStandardOutput = True
        psi.RedirectStandardError = True
        psi.CreateNoWindow = True

        serverProc = New Process()
        serverProc.StartInfo = psi
        AddHandler serverProc.OutputDataReceived, AddressOf OnOutput
        AddHandler serverProc.ErrorDataReceived, AddressOf OnOutput
        AddHandler serverProc.Exited, AddressOf OnExited
        serverProc.EnableRaisingEvents = True

        Try
            serverProc.Start()
            serverProc.BeginOutputReadLine()
            serverProc.BeginErrorReadLine()
            AppendLog("Server started: " & exePath)
            btnStart.Text = "Server Running..."
            btnStart.Enabled = False
        Catch ex As Exception
            AppendLog("Failed to start server: " & ex.ToString())
        End Try
    End Sub

    Private Sub OnOutput(sender As Object, e As DataReceivedEventArgs)
        If e.Data IsNot Nothing Then
            AppendLog(e.Data)
        End If
    End Sub

    Private Sub OnExited(sender As Object, e As EventArgs)
        AppendLog("Server process exited.")
        Me.BeginInvoke(Sub()
                           btnStart.Enabled = True
                           btnStart.Text = "Start Server (Debug)"
                       End Sub)
    End Sub

    Private Sub AppendLog(text As String)
        If txtLog.InvokeRequired Then
            txtLog.Invoke(Sub() txtLog.AppendText(text & Environment.NewLine))
        Else
            txtLog.AppendText(text & Environment.NewLine)
        End If
    End Sub
End Class
