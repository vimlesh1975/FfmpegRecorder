Imports System.Collections.Generic
Imports System.Globalization
Imports System.IO
Imports Microsoft.Data.Sqlite

Public NotInheritable Class RecordedFileRecord
    Public Property Id As Long
    Public Property FilePath As String = String.Empty
    Public Property FileName As String = String.Empty
    Public Property DirectoryPath As String = String.Empty
    Public Property SourceName As String = String.Empty
    Public Property DeviceOrUrl As String = String.Empty
    Public Property ProfileName As String = String.Empty
    Public Property RecordingMode As String = String.Empty
    Public Property InputMode As String = String.Empty
    Public Property RecordedAtUtc As DateTime
    Public Property DurationSeconds As Double
    Public Property FileSizeBytes As Long
    Public Property Container As String = String.Empty
    Public Property VideoCodec As String = String.Empty
    Public Property Width As Integer
    Public Property Height As Integer
    Public Property FrameRate As String = String.Empty
    Public Property AudioTrackCount As Integer
    Public Property AudioCodec As String = String.Empty
    Public Property ExistsOnDisk As Boolean = True
    Public Property IndexedAtUtc As DateTime
End Class

Public NotInheritable Class RecordedFileQuery
    Public Property SourceName As String
    Public Property ProfileName As String
    Public Property Search As String
    Public Property FromUtc As DateTime?
    Public Property ToUtc As DateTime?
    Public Property IncludeMissing As Boolean
    Public Property SortBy As String = "recordedAt"
    Public Property SortDescending As Boolean = True
    Public Property Limit As Integer = 100
    Public Property Offset As Integer = 0
End Class

Public NotInheritable Class RecordedFileQueryResult
    Public Property TotalCount As Integer
    Public Property Items As IReadOnlyList(Of RecordedFileRecord) = Array.Empty(Of RecordedFileRecord)()
    Public Property Sources As IReadOnlyList(Of String) = Array.Empty(Of String)()
    Public Property Profiles As IReadOnlyList(Of String) = Array.Empty(Of String)()
End Class

Public NotInheritable Class RecordingCatalogDatabase
    Private ReadOnly databasePathValue As String
    Private ReadOnly connectionString As String
    Private ReadOnly syncRoot As New Object()
    Private initialized As Boolean

    Public Sub New(Optional databasePath As String = Nothing)
        If String.IsNullOrWhiteSpace(databasePath) Then
            databasePathValue = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FfmpegRecorder",
                "recordings.db")
        Else
            databasePathValue = Path.GetFullPath(databasePath)
        End If

        Dim builder As New SqliteConnectionStringBuilder() With {
            .DataSource = databasePathValue,
            .Mode = SqliteOpenMode.ReadWriteCreate,
            .Cache = SqliteCacheMode.Shared
        }
        connectionString = builder.ToString()
    End Sub

    Public ReadOnly Property DatabasePath As String
        Get
            Return databasePathValue
        End Get
    End Property

    Public Sub EnsureInitialized()
        SyncLock syncRoot
            If initialized Then
                Return
            End If

            Dim folder = Path.GetDirectoryName(databasePathValue)
            If Not String.IsNullOrWhiteSpace(folder) Then
                Directory.CreateDirectory(folder)
            End If

            Using connection = OpenConnection()
                Using command = connection.CreateCommand()
                    command.CommandText = "
PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;

CREATE TABLE IF NOT EXISTS RecordedFiles (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    FilePath TEXT NOT NULL UNIQUE COLLATE NOCASE,
    FileName TEXT NOT NULL,
    DirectoryPath TEXT NOT NULL,
    SourceName TEXT NOT NULL DEFAULT '',
    DeviceOrUrl TEXT NOT NULL DEFAULT '',
    ProfileName TEXT NOT NULL DEFAULT '',
    RecordingMode TEXT NOT NULL DEFAULT '',
    InputMode TEXT NOT NULL DEFAULT '',
    RecordedAtUtc TEXT NOT NULL,
    DurationSeconds REAL NOT NULL DEFAULT 0,
    FileSizeBytes INTEGER NOT NULL DEFAULT 0,
    Container TEXT NOT NULL DEFAULT '',
    VideoCodec TEXT NOT NULL DEFAULT '',
    Width INTEGER NOT NULL DEFAULT 0,
    Height INTEGER NOT NULL DEFAULT 0,
    FrameRate TEXT NOT NULL DEFAULT '',
    AudioTrackCount INTEGER NOT NULL DEFAULT 0,
    AudioCodec TEXT NOT NULL DEFAULT '',
    ExistsOnDisk INTEGER NOT NULL DEFAULT 1,
    IndexedAtUtc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS IX_RecordedFiles_RecordedAtUtc ON RecordedFiles(RecordedAtUtc DESC);
CREATE INDEX IF NOT EXISTS IX_RecordedFiles_SourceName ON RecordedFiles(SourceName);
CREATE INDEX IF NOT EXISTS IX_RecordedFiles_ExistsOnDisk ON RecordedFiles(ExistsOnDisk);
"
                    command.ExecuteNonQuery()
                End Using
            End Using

            initialized = True
        End SyncLock
    End Sub

    Private Function OpenConnection() As SqliteConnection
        Dim connection As New SqliteConnection(connectionString)
        connection.Open()

        Using pragma = connection.CreateCommand()
            pragma.CommandText = "PRAGMA busy_timeout=5000;"
            pragma.ExecuteNonQuery()
        End Using

        Return connection
    End Function

    Public Sub UpsertFile(record As RecordedFileRecord)
        If record Is Nothing OrElse String.IsNullOrWhiteSpace(record.FilePath) Then
            Return
        End If

        EnsureInitialized()

        SyncLock syncRoot
            Using connection = OpenConnection()
                Using command = connection.CreateCommand()
                    command.CommandText = "
INSERT INTO RecordedFiles (
    FilePath, FileName, DirectoryPath, SourceName, DeviceOrUrl, ProfileName, RecordingMode, InputMode,
    RecordedAtUtc, DurationSeconds, FileSizeBytes, Container, VideoCodec, Width, Height, FrameRate,
    AudioTrackCount, AudioCodec, ExistsOnDisk, IndexedAtUtc
)
VALUES (
    $FilePath, $FileName, $DirectoryPath, $SourceName, $DeviceOrUrl, $ProfileName, $RecordingMode, $InputMode,
    $RecordedAtUtc, $DurationSeconds, $FileSizeBytes, $Container, $VideoCodec, $Width, $Height, $FrameRate,
    $AudioTrackCount, $AudioCodec, $ExistsOnDisk, $IndexedAtUtc
)
ON CONFLICT(FilePath) DO UPDATE SET
    FileName = excluded.FileName,
    DirectoryPath = excluded.DirectoryPath,
    SourceName = CASE WHEN excluded.SourceName <> '' THEN excluded.SourceName ELSE RecordedFiles.SourceName END,
    DeviceOrUrl = CASE WHEN excluded.DeviceOrUrl <> '' THEN excluded.DeviceOrUrl ELSE RecordedFiles.DeviceOrUrl END,
    ProfileName = CASE WHEN excluded.ProfileName <> '' THEN excluded.ProfileName ELSE RecordedFiles.ProfileName END,
    RecordingMode = CASE WHEN excluded.RecordingMode <> '' THEN excluded.RecordingMode ELSE RecordedFiles.RecordingMode END,
    InputMode = CASE WHEN excluded.InputMode <> '' THEN excluded.InputMode ELSE RecordedFiles.InputMode END,
    RecordedAtUtc = excluded.RecordedAtUtc,
    DurationSeconds = CASE WHEN excluded.DurationSeconds > 0 THEN excluded.DurationSeconds ELSE RecordedFiles.DurationSeconds END,
    FileSizeBytes = excluded.FileSizeBytes,
    Container = CASE WHEN excluded.Container <> '' THEN excluded.Container ELSE RecordedFiles.Container END,
    VideoCodec = CASE WHEN excluded.VideoCodec <> '' THEN excluded.VideoCodec ELSE RecordedFiles.VideoCodec END,
    Width = CASE WHEN excluded.Width > 0 THEN excluded.Width ELSE RecordedFiles.Width END,
    Height = CASE WHEN excluded.Height > 0 THEN excluded.Height ELSE RecordedFiles.Height END,
    FrameRate = CASE WHEN excluded.FrameRate <> '' THEN excluded.FrameRate ELSE RecordedFiles.FrameRate END,
    AudioTrackCount = CASE WHEN excluded.AudioTrackCount > 0 THEN excluded.AudioTrackCount ELSE RecordedFiles.AudioTrackCount END,
    AudioCodec = CASE WHEN excluded.AudioCodec <> '' THEN excluded.AudioCodec ELSE RecordedFiles.AudioCodec END,
    ExistsOnDisk = excluded.ExistsOnDisk,
    IndexedAtUtc = excluded.IndexedAtUtc;
"
                    command.Parameters.AddWithValue("$FilePath", record.FilePath)
                    command.Parameters.AddWithValue("$FileName", If(record.FileName, String.Empty))
                    command.Parameters.AddWithValue("$DirectoryPath", If(record.DirectoryPath, String.Empty))
                    command.Parameters.AddWithValue("$SourceName", If(record.SourceName, String.Empty))
                    command.Parameters.AddWithValue("$DeviceOrUrl", If(record.DeviceOrUrl, String.Empty))
                    command.Parameters.AddWithValue("$ProfileName", If(record.ProfileName, String.Empty))
                    command.Parameters.AddWithValue("$RecordingMode", If(record.RecordingMode, String.Empty))
                    command.Parameters.AddWithValue("$InputMode", If(record.InputMode, String.Empty))
                    command.Parameters.AddWithValue("$RecordedAtUtc", record.RecordedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
                    command.Parameters.AddWithValue("$DurationSeconds", record.DurationSeconds)
                    command.Parameters.AddWithValue("$FileSizeBytes", record.FileSizeBytes)
                    command.Parameters.AddWithValue("$Container", If(record.Container, String.Empty))
                    command.Parameters.AddWithValue("$VideoCodec", If(record.VideoCodec, String.Empty))
                    command.Parameters.AddWithValue("$Width", record.Width)
                    command.Parameters.AddWithValue("$Height", record.Height)
                    command.Parameters.AddWithValue("$FrameRate", If(record.FrameRate, String.Empty))
                    command.Parameters.AddWithValue("$AudioTrackCount", record.AudioTrackCount)
                    command.Parameters.AddWithValue("$AudioCodec", If(record.AudioCodec, String.Empty))
                    command.Parameters.AddWithValue("$ExistsOnDisk", If(record.ExistsOnDisk, 1, 0))
                    command.Parameters.AddWithValue("$IndexedAtUtc", record.IndexedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
                    command.ExecuteNonQuery()
                End Using
            End Using
        End SyncLock
    End Sub

    Public Function GetById(id As Long) As RecordedFileRecord
        EnsureInitialized()

        Using connection = OpenConnection()
            Using command = connection.CreateCommand()
                command.CommandText = "SELECT * FROM RecordedFiles WHERE Id = $Id LIMIT 1;"
                command.Parameters.AddWithValue("$Id", id)

                Using reader = command.ExecuteReader()
                    If reader.Read() Then
                        Return ReadRecord(reader)
                    End If
                End Using
            End Using
        End Using

        Return Nothing
    End Function

    Public Function QueryFiles(query As RecordedFileQuery) As RecordedFileQueryResult
        EnsureInitialized()

        Dim q = If(query, New RecordedFileQuery())
        Dim whereClauses As New List(Of String)()
        Dim parameters As New List(Of SqliteParameter)()

        If Not q.IncludeMissing Then
            whereClauses.Add("ExistsOnDisk = 1")
        End If

        If Not String.IsNullOrWhiteSpace(q.SourceName) Then
            whereClauses.Add("UPPER(SourceName) = UPPER($SourceName)")
            parameters.Add(New SqliteParameter("$SourceName", q.SourceName.Trim()))
        End If

        If Not String.IsNullOrWhiteSpace(q.ProfileName) Then
            whereClauses.Add("UPPER(ProfileName) = UPPER($ProfileName)")
            parameters.Add(New SqliteParameter("$ProfileName", q.ProfileName.Trim()))
        End If

        If Not String.IsNullOrWhiteSpace(q.Search) Then
            whereClauses.Add("(FileName LIKE $Search OR ProfileName LIKE $Search OR SourceName LIKE $Search OR VideoCodec LIKE $Search)")
            parameters.Add(New SqliteParameter("$Search", $"%{q.Search.Trim()}%"))
        End If

        If q.FromUtc.HasValue Then
            whereClauses.Add("RecordedAtUtc >= $FromUtc")
            parameters.Add(New SqliteParameter("$FromUtc", q.FromUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))
        End If

        If q.ToUtc.HasValue Then
            whereClauses.Add("RecordedAtUtc <= $ToUtc")
            parameters.Add(New SqliteParameter("$ToUtc", q.ToUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))
        End If

        Dim whereSql = If(whereClauses.Count > 0, "WHERE " & String.Join(" AND ", whereClauses), String.Empty)
        Dim orderColumn = ResolveSortColumn(q.SortBy)
        Dim orderDirection = If(q.SortDescending, "DESC", "ASC")
        Dim safeLimit = Math.Max(1, Math.Min(500, q.Limit))
        Dim safeOffset = Math.Max(0, q.Offset)

        Dim result As New RecordedFileQueryResult()

        Using connection = OpenConnection()
            Using countCmd = connection.CreateCommand()
                countCmd.CommandText = $"SELECT COUNT(*) FROM RecordedFiles {whereSql};"
                For Each param In parameters
                    countCmd.Parameters.Add(New SqliteParameter(param.ParameterName, param.Value))
                Next
                result.TotalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture)
            End Using

            Dim items As New List(Of RecordedFileRecord)()
            Using listCmd = connection.CreateCommand()
                listCmd.CommandText = $"SELECT * FROM RecordedFiles {whereSql} ORDER BY {orderColumn} {orderDirection}, Id DESC LIMIT $Limit OFFSET $Offset;"
                For Each param In parameters
                    listCmd.Parameters.Add(New SqliteParameter(param.ParameterName, param.Value))
                Next
                listCmd.Parameters.AddWithValue("$Limit", safeLimit)
                listCmd.Parameters.AddWithValue("$Offset", safeOffset)

                Using reader = listCmd.ExecuteReader()
                    While reader.Read()
                        items.Add(ReadRecord(reader))
                    End While
                End Using
            End Using
            result.Items = items

            result.Sources = ReadDistinctColumn(connection, "SourceName")
            result.Profiles = ReadDistinctColumn(connection, "ProfileName")
        End Using

        Return result
    End Function

    Public Sub MarkMissingFile(filePath As String)
        If String.IsNullOrWhiteSpace(filePath) Then
            Return
        End If

        EnsureInitialized()

        SyncLock syncRoot
            Using connection = OpenConnection()
                Using command = connection.CreateCommand()
                    command.CommandText = "UPDATE RecordedFiles SET ExistsOnDisk = 0 WHERE FilePath = $FilePath;"
                    command.Parameters.AddWithValue("$FilePath", filePath)
                    command.ExecuteNonQuery()
                End Using
            End Using
        End SyncLock
    End Sub

    Public Sub ReconcileExistingFiles(existingPaths As HashSet(Of String))
        EnsureInitialized()

        SyncLock syncRoot
            Using connection = OpenConnection()
                Using transaction = connection.BeginTransaction()
                    Dim missingIds As New List(Of Long)()
                    Dim restoredIds As New List(Of Long)()

                    Using selectCmd = connection.CreateCommand()
                        selectCmd.Transaction = transaction
                        selectCmd.CommandText = "SELECT Id, FilePath, ExistsOnDisk FROM RecordedFiles;"
                        Using reader = selectCmd.ExecuteReader()
                            While reader.Read()
                                Dim id = reader.GetInt64(0)
                                Dim pathValue = reader.GetString(1)
                                Dim currentlyExists = reader.GetInt64(2) <> 0
                                Dim actuallyExists = existingPaths.Contains(pathValue)

                                If currentlyExists AndAlso Not actuallyExists Then
                                    missingIds.Add(id)
                                ElseIf Not currentlyExists AndAlso actuallyExists Then
                                    restoredIds.Add(id)
                                End If
                            End While
                        End Using
                    End Using

                    UpdateExistsFlag(connection, transaction, missingIds, False)
                    UpdateExistsFlag(connection, transaction, restoredIds, True)
                    transaction.Commit()
                End Using
            End Using
        End SyncLock
    End Sub

    Public Sub MarkAllDeletedUnder(rootDirectory As String)
        If String.IsNullOrWhiteSpace(rootDirectory) Then
            Return
        End If

        EnsureInitialized()

        Dim normalizedRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) & Path.DirectorySeparatorChar

        SyncLock syncRoot
            Using connection = OpenConnection()
                Using command = connection.CreateCommand()
                    command.CommandText = "UPDATE RecordedFiles SET ExistsOnDisk = 0 WHERE FilePath LIKE $Prefix;"
                    command.Parameters.AddWithValue("$Prefix", $"{normalizedRoot}%")
                    command.ExecuteNonQuery()
                End Using
            End Using
        End SyncLock
    End Sub

    Private Shared Sub UpdateExistsFlag(connection As SqliteConnection, transaction As SqliteTransaction, ids As List(Of Long), exists As Boolean)
        If ids.Count = 0 Then
            Return
        End If

        Using command = connection.CreateCommand()
            command.Transaction = transaction
            command.CommandText = "UPDATE RecordedFiles SET ExistsOnDisk = $Exists WHERE Id = $Id;"
            Dim existsParam = command.Parameters.Add("$Exists", SqliteType.Integer)
            existsParam.Value = If(exists, 1, 0)
            Dim idParam = command.Parameters.Add("$Id", SqliteType.Integer)

            For Each id In ids
                idParam.Value = id
                command.ExecuteNonQuery()
            Next
        End Using
    End Sub

    Private Shared Function ReadDistinctColumn(connection As SqliteConnection, columnName As String) As IReadOnlyList(Of String)
        Dim values As New List(Of String)()

        Using command = connection.CreateCommand()
            command.CommandText = $"SELECT DISTINCT {columnName} FROM RecordedFiles WHERE {columnName} <> '' AND ExistsOnDisk = 1 ORDER BY {columnName} ASC;"
            Using reader = command.ExecuteReader()
                While reader.Read()
                    values.Add(reader.GetString(0))
                End While
            End Using
        End Using

        Return values
    End Function

    Private Shared Function ResolveSortColumn(sortBy As String) As String
        Select Case If(sortBy, String.Empty).Trim().ToLowerInvariant()
            Case "filename"
                Return "FileName"
            Case "source"
                Return "SourceName"
            Case "profile"
                Return "ProfileName"
            Case "duration"
                Return "DurationSeconds"
            Case "size"
                Return "FileSizeBytes"
            Case Else
                Return "RecordedAtUtc"
        End Select
    End Function

    Private Shared Function ReadRecord(reader As SqliteDataReader) As RecordedFileRecord
        Dim recordedAt = DateTime.UtcNow
        DateTime.TryParse(reader.GetString(reader.GetOrdinal("RecordedAtUtc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, recordedAt)

        Dim indexedAt = DateTime.UtcNow
        DateTime.TryParse(reader.GetString(reader.GetOrdinal("IndexedAtUtc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, indexedAt)

        Return New RecordedFileRecord With {
            .Id = reader.GetInt64(reader.GetOrdinal("Id")),
            .FilePath = reader.GetString(reader.GetOrdinal("FilePath")),
            .FileName = reader.GetString(reader.GetOrdinal("FileName")),
            .DirectoryPath = reader.GetString(reader.GetOrdinal("DirectoryPath")),
            .SourceName = reader.GetString(reader.GetOrdinal("SourceName")),
            .DeviceOrUrl = reader.GetString(reader.GetOrdinal("DeviceOrUrl")),
            .ProfileName = reader.GetString(reader.GetOrdinal("ProfileName")),
            .RecordingMode = reader.GetString(reader.GetOrdinal("RecordingMode")),
            .InputMode = reader.GetString(reader.GetOrdinal("InputMode")),
            .RecordedAtUtc = recordedAt,
            .DurationSeconds = reader.GetDouble(reader.GetOrdinal("DurationSeconds")),
            .FileSizeBytes = reader.GetInt64(reader.GetOrdinal("FileSizeBytes")),
            .Container = reader.GetString(reader.GetOrdinal("Container")),
            .VideoCodec = reader.GetString(reader.GetOrdinal("VideoCodec")),
            .Width = reader.GetInt32(reader.GetOrdinal("Width")),
            .Height = reader.GetInt32(reader.GetOrdinal("Height")),
            .FrameRate = reader.GetString(reader.GetOrdinal("FrameRate")),
            .AudioTrackCount = reader.GetInt32(reader.GetOrdinal("AudioTrackCount")),
            .AudioCodec = reader.GetString(reader.GetOrdinal("AudioCodec")),
            .ExistsOnDisk = reader.GetInt64(reader.GetOrdinal("ExistsOnDisk")) <> 0,
            .IndexedAtUtc = indexedAt
        }
    End Function
End Class

