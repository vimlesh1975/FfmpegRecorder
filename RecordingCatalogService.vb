Imports System.Collections.Concurrent
Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks

Public NotInheritable Class LiveRecorderChannelStatus
    Public Property Channel As String = String.Empty
    Public Property IsRecording As Boolean
    Public Property StatusText As String = String.Empty
    Public Property ProfileName As String = String.Empty
    Public Property RecordingMode As String = String.Empty
    Public Property StartedAtUtc As DateTime?
    Public Property ElapsedSeconds As Double
End Class

Public NotInheritable Class RecordingSessionMetadata
    Public Property OutputFolder As String = String.Empty
    Public Property SourceName As String = String.Empty
    Public Property DeviceOrUrl As String = String.Empty
    Public Property ProfileName As String = String.Empty
    Public Property RecordingMode As String = String.Empty
    Public Property InputMode As String = String.Empty
End Class

Public NotInheritable Class RecordingCatalogService
    Implements IDisposable

    Private Shared ReadOnly MediaExtensions As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        ".mxf", ".mp4", ".mov", ".ts", ".mkv", ".avi"
    }

    Private ReadOnly databaseValue As RecordingCatalogDatabase
    Private ReadOnly sessionByFolder As New ConcurrentDictionary(Of String, RecordingSessionMetadata)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly pendingFiles As New ConcurrentDictionary(Of String, DateTime)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly workerCts As New CancellationTokenSource()
    Private ReadOnly watcherSync As New Object()

    Private watcher As FileSystemWatcher
    Private currentRootDirectory As String = String.Empty
    Private workerTask As Task
    Private isRescanning As Integer
    Private disposed As Boolean

    Public Sub New(database As RecordingCatalogDatabase)
        Me.databaseValue = database
    End Sub

    Public Shared ReadOnly Property Instance As RecordingCatalogService = CreateDefaultInstance()

    Private Shared Function CreateDefaultInstance() As RecordingCatalogService
        Return New RecordingCatalogService(New RecordingCatalogDatabase())
    End Function

    Public ReadOnly Property Database As RecordingCatalogDatabase
        Get
            Return databaseValue
        End Get
    End Property

    Public Sub Start(rootDirectory As String)
        databaseValue.EnsureInitialized()
        UpdateRootDirectory(rootDirectory)

        If workerTask Is Nothing Then
            workerTask = Task.Run(AddressOf ProcessPendingLoopAsync)
        End If
    End Sub

    Public Sub UpdateRootDirectory(rootDirectory As String)
        Dim normalized = RecordingDirectorySettings.NormalizeRecordingDirectory(rootDirectory)
        Directory.CreateDirectory(normalized)

        SyncLock watcherSync
            If String.Equals(currentRootDirectory, normalized, StringComparison.OrdinalIgnoreCase) AndAlso watcher IsNot Nothing Then
                Return
            End If

            currentRootDirectory = normalized

            If watcher IsNot Nothing Then
                RemoveHandler watcher.Created, AddressOf OnFileEvent
                RemoveHandler watcher.Changed, AddressOf OnFileEvent
                RemoveHandler watcher.Renamed, AddressOf OnFileRenamed
                RemoveHandler watcher.Deleted, AddressOf OnFileDeleted
                watcher.Dispose()
                watcher = Nothing
            End If

            watcher = New FileSystemWatcher(normalized) With {
                .IncludeSubdirectories = True,
                .NotifyFilter = NotifyFilters.FileName Or NotifyFilters.LastWrite Or NotifyFilters.Size,
                .EnableRaisingEvents = True
            }
            AddHandler watcher.Created, AddressOf OnFileEvent
            AddHandler watcher.Changed, AddressOf OnFileEvent
            AddHandler watcher.Renamed, AddressOf OnFileRenamed
            AddHandler watcher.Deleted, AddressOf OnFileDeleted
        End SyncLock

        TriggerRescan()
    End Sub

    Public Sub RegisterSession(metadata As RecordingSessionMetadata)
        If metadata Is Nothing OrElse String.IsNullOrWhiteSpace(metadata.OutputFolder) Then
            Return
        End If

        Dim normalizedFolder = NormalizeFolderPath(metadata.OutputFolder)
        sessionByFolder(normalizedFolder) = metadata
    End Sub

    Public Sub CompleteSession(outputFolder As String)
        If String.IsNullOrWhiteSpace(outputFolder) Then
            Return
        End If

        Dim normalizedFolder = NormalizeFolderPath(outputFolder)

        If Directory.Exists(normalizedFolder) Then
            For Each filePath In Directory.EnumerateFiles(normalizedFolder, "*", SearchOption.TopDirectoryOnly)
                If IsSupportedMediaFile(filePath) Then
                    EnqueueFile(filePath, delayMilliseconds:=1200)
                End If
            Next
        End If
    End Sub

    Public Sub NotifyDirectoryCleared(rootDirectory As String)
        databaseValue.MarkAllDeletedUnder(rootDirectory)
    End Sub

    Public Sub TriggerRescan()
        If disposed OrElse Interlocked.CompareExchange(isRescanning, 1, 0) <> 0 Then
            Return
        End If

        Task.Run(
            Sub()
                Try
                    ScanRootDirectory()
                Catch
                Finally
                    Interlocked.Exchange(isRescanning, 0)
                End Try
            End Sub)
    End Sub

    Private Sub ScanRootDirectory()
        Dim rootDir = currentRootDirectory
        If String.IsNullOrWhiteSpace(rootDir) OrElse Not Directory.Exists(rootDir) Then
            Return
        End If

        Dim existingPaths As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        For Each filePath In Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            If workerCts.IsCancellationRequested Then
                Return
            End If

            If Not IsSupportedMediaFile(filePath) Then
                Continue For
            End If

            Dim fullPath = Path.GetFullPath(filePath)
            existingPaths.Add(fullPath)

            If Not IsFileLocked(fullPath) Then
                IndexSingleFile(fullPath)
            Else
                EnqueueFile(fullPath, delayMilliseconds:=2500)
            End If
        Next

        databaseValue.ReconcileExistingFiles(existingPaths)
    End Sub

    Private Sub OnFileEvent(sender As Object, e As FileSystemEventArgs)
        If IsSupportedMediaFile(e.FullPath) Then
            EnqueueFile(e.FullPath, delayMilliseconds:=1800)

            ' In segment mode, when a new segment is created, older files in the same folder may now be closed.
            If e.ChangeType = WatcherChangeTypes.Created Then
                Dim folder = Path.GetDirectoryName(e.FullPath)
                If Not String.IsNullOrWhiteSpace(folder) AndAlso Directory.Exists(folder) Then
                    Try
                        For Each sibling In Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
                            If Not String.Equals(sibling, e.FullPath, StringComparison.OrdinalIgnoreCase) AndAlso IsSupportedMediaFile(sibling) Then
                                EnqueueFile(sibling, delayMilliseconds:=1000)
                            End If
                        Next
                    Catch
                    End Try
                End If
            End If
        End If
    End Sub

    Private Sub OnFileRenamed(sender As Object, e As RenamedEventArgs)
        If IsSupportedMediaFile(e.OldFullPath) Then
            databaseValue.MarkMissingFile(Path.GetFullPath(e.OldFullPath))
        End If

        If IsSupportedMediaFile(e.FullPath) Then
            EnqueueFile(e.FullPath, delayMilliseconds:=1000)
        End If
    End Sub

    Private Sub OnFileDeleted(sender As Object, e As FileSystemEventArgs)
        If IsSupportedMediaFile(e.FullPath) Then
            databaseValue.MarkMissingFile(Path.GetFullPath(e.FullPath))
        End If
    End Sub

    Private Sub EnqueueFile(filePath As String, delayMilliseconds As Integer)
        If disposed OrElse String.IsNullOrWhiteSpace(filePath) Then
            Return
        End If

        Dim fullPath = Path.GetFullPath(filePath)
        pendingFiles(fullPath) = DateTime.UtcNow.AddMilliseconds(Math.Max(250, delayMilliseconds))
    End Sub

    Private Async Function ProcessPendingLoopAsync() As Task
        While Not workerCts.IsCancellationRequested
            Try
                Dim nowUtc = DateTime.UtcNow
                For Each kvp In pendingFiles.ToArray()
                    If workerCts.IsCancellationRequested Then
                        Exit For
                    End If

                    If kvp.Value > nowUtc Then
                        Continue For
                    End If

                    Dim removedTime As DateTime
                    If Not pendingFiles.TryRemove(kvp.Key, removedTime) Then
                        Continue For
                    End If

                    If Not File.Exists(kvp.Key) Then
                        databaseValue.MarkMissingFile(kvp.Key)
                        Continue For
                    End If

                    If IsFileLocked(kvp.Key) Then
                        ' Still actively being written by FFmpeg; re-check later.
                        pendingFiles(kvp.Key) = DateTime.UtcNow.AddSeconds(3)
                        Continue For
                    End If

                    IndexSingleFile(kvp.Key)
                Next

                Await Task.Delay(750, workerCts.Token)
            Catch ex As OperationCanceledException
                Exit While
            Catch
            End Try
        End While
    End Function

    Private Sub IndexSingleFile(filePath As String)
        Try
            If Not File.Exists(filePath) Then
                databaseValue.MarkMissingFile(filePath)
                Return
            End If

            Dim info As New FileInfo(filePath)
            If info.Length <= 0 Then
                Return
            End If

            Dim folder = NormalizeFolderPath(info.DirectoryName)
            Dim sessionMeta As RecordingSessionMetadata = Nothing
            sessionByFolder.TryGetValue(folder, sessionMeta)

            Dim sourceName = If(sessionMeta IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(sessionMeta.SourceName),
                                sessionMeta.SourceName,
                                InferSourceNameFromFolder(info.DirectoryName))

            Dim record As New RecordedFileRecord With {
                .FilePath = info.FullName,
                .FileName = info.Name,
                .DirectoryPath = If(info.DirectoryName, String.Empty),
                .SourceName = sourceName,
                .DeviceOrUrl = If(sessionMeta?.DeviceOrUrl, String.Empty),
                .ProfileName = If(sessionMeta?.ProfileName, String.Empty),
                .RecordingMode = If(sessionMeta?.RecordingMode, String.Empty),
                .InputMode = If(sessionMeta?.InputMode, String.Empty),
                .RecordedAtUtc = info.CreationTimeUtc,
                .FileSizeBytes = info.Length,
                .Container = info.Extension.TrimStart("."c).ToUpperInvariant(),
                .ExistsOnDisk = True,
                .IndexedAtUtc = DateTime.UtcNow
            }

            PopulateMediaInfo(record)
            databaseValue.UpsertFile(record)
        Catch
        End Try
    End Sub

    Private Sub PopulateMediaInfo(record As RecordedFileRecord)
        Try
            Dim rows = MediaInfoProvider.Read(record.FilePath, workerCts.Token)
            Dim audioSections As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim fallbackDurationSeconds = 0.0

            For Each row In rows
                Dim section = If(row.Section, String.Empty).Trim()
                Dim propName = If(row.Property, String.Empty).Trim()
                Dim value = If(row.Value, String.Empty).Trim()

                If String.IsNullOrWhiteSpace(value) Then
                    Continue For
                End If

                If section.Equals("MediaInfo", StringComparison.OrdinalIgnoreCase) AndAlso propName.Equals("Duration", StringComparison.OrdinalIgnoreCase) Then
                    Dim parsed = ParseDurationSeconds(value)
                    If parsed > 0 Then
                        fallbackDurationSeconds = parsed
                    End If
                ElseIf section.Equals("General", StringComparison.OrdinalIgnoreCase) Then
                    If propName.Equals("Format", StringComparison.OrdinalIgnoreCase) AndAlso String.IsNullOrWhiteSpace(record.Container) Then
                        record.Container = value
                    ElseIf propName.Equals("Duration", StringComparison.OrdinalIgnoreCase) Then
                        Dim parsed = ParseDurationSeconds(value)
                        If parsed > 0 Then
                            record.DurationSeconds = parsed
                        End If
                    End If
                ElseIf section.StartsWith("Video", StringComparison.OrdinalIgnoreCase) Then
                    If propName.Equals("Format", StringComparison.OrdinalIgnoreCase) AndAlso String.IsNullOrWhiteSpace(record.VideoCodec) Then
                        record.VideoCodec = value
                    ElseIf propName.Equals("Width", StringComparison.OrdinalIgnoreCase) AndAlso record.Width <= 0 Then
                        record.Width = ParseIntegerDigits(value)
                    ElseIf propName.Equals("Height", StringComparison.OrdinalIgnoreCase) AndAlso record.Height <= 0 Then
                        record.Height = ParseIntegerDigits(value)
                    ElseIf propName.Equals("Frame rate", StringComparison.OrdinalIgnoreCase) AndAlso String.IsNullOrWhiteSpace(record.FrameRate) Then
                        record.FrameRate = value
                    ElseIf propName.Equals("Duration", StringComparison.OrdinalIgnoreCase) AndAlso record.DurationSeconds <= 0 Then
                        Dim parsed = ParseDurationSeconds(value)
                        If parsed > 0 Then
                            record.DurationSeconds = parsed
                        End If
                    End If
                ElseIf section.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) Then
                    audioSections.Add(section)
                    If propName.Equals("Format", StringComparison.OrdinalIgnoreCase) AndAlso String.IsNullOrWhiteSpace(record.AudioCodec) Then
                        record.AudioCodec = value
                    End If
                End If
            Next

            If record.DurationSeconds <= 0 AndAlso fallbackDurationSeconds > 0 Then
                record.DurationSeconds = fallbackDurationSeconds
            End If

            record.AudioTrackCount = audioSections.Count
        Catch
        End Try
    End Sub

    Private Shared Function ParseIntegerDigits(value As String) As Integer
        Dim digits = New String(value.Where(AddressOf Char.IsDigit).ToArray())
        Dim parsed As Integer
        If Integer.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, parsed) Then
            Return parsed
        End If
        Return 0
    End Function

    Private Shared Function ParseDurationSeconds(value As String) As Double
        Dim exactFormats = {
            "mm\:ss\.fff",
            "m\:ss\.fff",
            "mm\:ss",
            "m\:ss",
            "hh\:mm\:ss\.fff",
            "h\:mm\:ss\.fff",
            "hh\:mm\:ss",
            "h\:mm\:ss"
        }
        Dim ts As TimeSpan
        If TimeSpan.TryParseExact(value.Trim(), exactFormats, CultureInfo.InvariantCulture, ts) Then
            Return ts.TotalSeconds
        End If

        Dim totalSeconds = 0.0
        Dim matched = False

        Dim hMatch = Regex.Match(value, "(\d+)\s*h")
        If hMatch.Success Then
            totalSeconds += Integer.Parse(hMatch.Groups(1).Value, CultureInfo.InvariantCulture) * 3600.0
            matched = True
        End If

        Dim mMatch = Regex.Match(value, "(\d+)\s*min")
        If mMatch.Success Then
            totalSeconds += Integer.Parse(mMatch.Groups(1).Value, CultureInfo.InvariantCulture) * 60.0
            matched = True
        End If

        Dim sMatch = Regex.Match(value, "(\d+(?:\.\d+)?)\s*s\b")
        If sMatch.Success Then
            totalSeconds += Double.Parse(sMatch.Groups(1).Value, CultureInfo.InvariantCulture)
            matched = True
        End If

        Dim msMatch = Regex.Match(value, "(\d+)\s*ms")
        If msMatch.Success Then
            totalSeconds += Integer.Parse(msMatch.Groups(1).Value, CultureInfo.InvariantCulture) / 1000.0
            matched = True
        End If

        Return If(matched, totalSeconds, 0.0)
    End Function

    Private Shared Function InferSourceNameFromFolder(directoryPath As String) As String
        If String.IsNullOrWhiteSpace(directoryPath) Then
            Return String.Empty
        End If

        Return Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    End Function

    Private Shared Function NormalizeFolderPath(folderPath As String) As String
        If String.IsNullOrWhiteSpace(folderPath) Then
            Return String.Empty
        End If

        Return Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    End Function

    Private Shared Function IsSupportedMediaFile(filePath As String) As Boolean
        If String.IsNullOrWhiteSpace(filePath) Then
            Return False
        End If

        If filePath.Contains(".ffmbc-temp", StringComparison.OrdinalIgnoreCase) Then
            Return False
        End If

        Dim ext = Path.GetExtension(filePath)
        Return MediaExtensions.Contains(ext)
    End Function

    Private Shared Function IsFileLocked(filePath As String) As Boolean
        Try
            Using stream As New FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None)
                Return False
            End Using
        Catch ex As IOException
            Return True
        Catch
            Return False
        End Try
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        If disposed Then
            Return
        End If

        disposed = True
        workerCts.Cancel()

        SyncLock watcherSync
            If watcher IsNot Nothing Then
                watcher.EnableRaisingEvents = False
                watcher.Dispose()
                watcher = Nothing
            End If
        End SyncLock

        workerCts.Dispose()
    End Sub
End Class

