Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Net
Imports System.Net.Sockets
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.AspNetCore.Hosting
Imports Microsoft.AspNetCore.Http
Imports Microsoft.Extensions.Logging

Public NotInheritable Class RecordingWebServer
    Implements IDisposable

    Private ReadOnly catalogService As RecordingCatalogService
    Private ReadOnly portValue As Integer
    Private ReadOnly serverCts As New CancellationTokenSource()
    Private ReadOnly statusProvider As Func(Of IReadOnlyList(Of LiveRecorderChannelStatus))
    Private ReadOnly thumbnailSemaphore As New SemaphoreSlim(2, 2)
    Private ReadOnly thumbnailCacheDir As String
    Private app As WebApplication
    Private runTask As Task
    Private disposed As Boolean

    Public Sub New(catalogService As RecordingCatalogService, Optional port As Integer = 24000, Optional statusProvider As Func(Of IReadOnlyList(Of LiveRecorderChannelStatus)) = Nothing)
        Me.catalogService = catalogService
        Me.portValue = port
        Me.statusProvider = statusProvider
        Me.thumbnailCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FfmpegRecorder",
            "thumbnails")
    End Sub

    Public ReadOnly Property Port As Integer
        Get
            Return portValue
        End Get
    End Property

    Public ReadOnly Property LocalUrl As String
        Get
            Return $"http://localhost:{portValue}"
        End Get
    End Property

    Public Function GetLanUrl() As String
        Try
            Dim hostEntry = Dns.GetHostEntry(Dns.GetHostName())
            Dim lanIp = hostEntry.AddressList.FirstOrDefault(
                Function(ip) ip.AddressFamily = AddressFamily.InterNetwork AndAlso Not IPAddress.IsLoopback(ip))
            If lanIp IsNot Nothing Then
                Return $"http://{lanIp}:{portValue}"
            End If
        Catch
        End Try

        Return LocalUrl
    End Function

    Public Sub Start()
        If app IsNot Nothing Then
            Return
        End If

        Dim builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders()
        builder.WebHost.UseUrls($"http://0.0.0.0:{portValue}")

        Dim webApp = builder.Build()

        webApp.MapGet("/", Function(context As HttpContext) As IResult
                               Return Results.Content(BuildWebUiHtml(), "text/html; charset=utf-8")
                           End Function)

        webApp.MapGet("/api/status", Function() As IResult
                                         Dim channels = If(statusProvider IsNot Nothing, statusProvider.Invoke(), Array.Empty(Of LiveRecorderChannelStatus)())
                                         Return Results.Json(New With {.channels = channels, .serverTimeUtc = DateTime.UtcNow})
                                     End Function)

        webApp.MapGet("/api/files", Function(context As HttpContext) As IResult
                                        Return HandleGetFiles(context)
                                    End Function)

        webApp.MapGet("/api/files/{id:long}/thumbnail", Function(context As HttpContext, id As Long) As Task(Of IResult)
                                                            Return HandleGetThumbnailAsync(context, id)
                                                        End Function)

        webApp.MapGet("/api/files/{id:long}/mediainfo", Function(context As HttpContext, id As Long) As IResult
                                                             Return HandleGetMediaInfo(context, id)
                                                         End Function)

        webApp.MapGet("/api/files/{id:long}/download", Function(context As HttpContext, id As Long) As IResult
                                                            Return HandleDownloadFile(id)
                                                        End Function)

        webApp.MapGet("/api/files/{id:long}/stream", Function(context As HttpContext, id As Long) As Task
                                                          Return HandleStreamFileAsync(context, id)
                                                      End Function)

        webApp.MapPost("/api/rescan", Function() As IResult
                                          catalogService.TriggerRescan()
                                          Return Results.Json(New With {.ok = True})
                                      End Function)

        app = webApp
        runTask = webApp.StartAsync(serverCts.Token)
    End Sub

    Private Function HandleGetFiles(context As HttpContext) As IResult
        Dim q = context.Request.Query
        Dim query As New RecordedFileQuery With {
            .SourceName = q("source").ToString(),
            .ProfileName = q("profile").ToString(),
            .Search = q("search").ToString(),
            .IncludeMissing = String.Equals(q("includeMissing").ToString(), "true", StringComparison.OrdinalIgnoreCase),
            .SortBy = If(String.IsNullOrWhiteSpace(q("sort").ToString()), "recordedAt", q("sort").ToString()),
            .SortDescending = Not String.Equals(q("dir").ToString(), "asc", StringComparison.OrdinalIgnoreCase)
        }

        Dim parsedLimit As Integer
        If Integer.TryParse(q("limit").ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, parsedLimit) Then
            query.Limit = parsedLimit
        End If

        Dim parsedOffset As Integer
        If Integer.TryParse(q("offset").ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, parsedOffset) Then
            query.Offset = parsedOffset
        End If

        Dim fromDate As DateTime
        If DateTime.TryParse(q("from").ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, fromDate) Then
            query.FromUtc = fromDate.ToUniversalTime()
        End If

        Dim toDate As DateTime
        If DateTime.TryParse(q("to").ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, toDate) Then
            If q("to").ToString().Length <= 10 Then
                toDate = toDate.Date.AddDays(1).AddTicks(-1)
            End If
            query.ToUtc = toDate.ToUniversalTime()
        End If

        Dim result = catalogService.Database.QueryFiles(query)
        Return Results.Json(result)
    End Function

    Private Function HandleGetMediaInfo(context As HttpContext, id As Long) As IResult
        Dim record = catalogService.Database.GetById(id)
        If record Is Nothing Then
            Return Results.NotFound(New With {.error = "File record not found."})
        End If

        If Not File.Exists(record.FilePath) Then
            catalogService.Database.MarkMissingFile(record.FilePath)
            Return Results.NotFound(New With {.error = "File does not exist on disk."})
        End If

        Try
            Dim rows = MediaInfoProvider.Read(record.FilePath, context.RequestAborted)
            Return Results.Json(New With {.file = record, .rows = rows})
        Catch ex As Exception
            Return Results.Problem(ex.Message)
        End Try
    End Function

    Private Function HandleDownloadFile(id As Long) As IResult
        Dim record = catalogService.Database.GetById(id)
        If record Is Nothing OrElse Not File.Exists(record.FilePath) Then
            If record IsNot Nothing Then
                catalogService.Database.MarkMissingFile(record.FilePath)
            End If
            Return Results.NotFound("File not found.")
        End If

        Return Results.File(record.FilePath, GetMimeType(record.FilePath), record.FileName, enableRangeProcessing:=True)
    End Function

    Private Async Function HandleGetThumbnailAsync(context As HttpContext, id As Long) As Task(Of IResult)
        Dim record = catalogService.Database.GetById(id)
        If record Is Nothing OrElse Not File.Exists(record.FilePath) Then
            Return Results.NotFound()
        End If

        Directory.CreateDirectory(thumbnailCacheDir)
        Dim cachePath = Path.Combine(thumbnailCacheDir, $"{id}.jpg")

        Try
            If File.Exists(cachePath) Then
                Dim cacheInfo As New FileInfo(cachePath)
                Dim sourceInfo As New FileInfo(record.FilePath)
                If cacheInfo.Length > 0 AndAlso cacheInfo.LastWriteTimeUtc >= sourceInfo.LastWriteTimeUtc Then
                    context.Response.Headers.CacheControl = "public, max-age=3600"
                    Return Results.File(cachePath, "image/jpeg")
                End If
            End If
        Catch
        End Try

        Dim ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")
        If Not File.Exists(ffmpegPath) Then
            Return Results.NotFound()
        End If

        Dim acquired = False
        Try
            acquired = Await thumbnailSemaphore.WaitAsync(TimeSpan.FromSeconds(15), context.RequestAborted)
            If Not acquired Then
                Return Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            End If

            ' Re-check cache after acquiring semaphore in case another request just generated it
            If File.Exists(cachePath) AndAlso New FileInfo(cachePath).Length > 0 AndAlso
                File.GetLastWriteTimeUtc(cachePath) >= File.GetLastWriteTimeUtc(record.FilePath) Then
                context.Response.Headers.CacheControl = "public, max-age=3600"
                Return Results.File(cachePath, "image/jpeg")
            End If

            Dim seekSeconds = If(record.DurationSeconds > 4.0, Math.Min(3.0, record.DurationSeconds * 0.25), 0.0)
            Dim args As New StringBuilder()
            args.Append("-hide_banner -loglevel error -y ")
            If seekSeconds > 0.2 Then
                args.Append("-ss ").Append(seekSeconds.ToString("0.###", CultureInfo.InvariantCulture)).Append(" ")
            End If
            args.Append("-i """).Append(record.FilePath.Replace("""", String.Empty)).Append(""" ")
            args.Append("-frames:v 1 -vf ""scale=320:-2"" -q:v 5 """).Append(cachePath.Replace("""", String.Empty)).Append("""")

            Dim startInfo As New ProcessStartInfo() With {
                .FileName = ffmpegPath,
                .Arguments = args.ToString(),
                .WorkingDirectory = AppContext.BaseDirectory,
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }

            Using process As New Process() With {.StartInfo = startInfo}
                If process.Start() Then
                    Using reg = context.RequestAborted.Register(
                        Sub()
                            Try
                                If Not process.HasExited Then process.Kill(entireProcessTree:=True)
                            Catch
                            End Try
                        End Sub)
                        Await process.WaitForExitAsync(context.RequestAborted)
                    End Using
                End If
            End Using

            If File.Exists(cachePath) AndAlso New FileInfo(cachePath).Length > 0 Then
                context.Response.Headers.CacheControl = "public, max-age=3600"
                Return Results.File(cachePath, "image/jpeg")
            End If
        Catch ex As OperationCanceledException
            Return Results.StatusCode(499)
        Catch
        Finally
            If acquired Then
                thumbnailSemaphore.Release()
            End If
        End Try

        Return Results.NotFound()
    End Function

    Private Async Function HandleStreamFileAsync(context As HttpContext, id As Long) As Task
        Dim record = catalogService.Database.GetById(id)
        If record Is Nothing OrElse Not File.Exists(record.FilePath) Then
            If record IsNot Nothing Then
                catalogService.Database.MarkMissingFile(record.FilePath)
            End If
            context.Response.StatusCode = StatusCodes.Status404NotFound
            Await context.Response.WriteAsync("File not found.")
            Return
        End If

        Dim ext = Path.GetExtension(record.FilePath)
        If String.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase) Then
            Dim result = Results.File(record.FilePath, "video/mp4", enableRangeProcessing:=True)
            Await result.ExecuteAsync(context)
            Return
        End If

        Dim ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")
        If Not File.Exists(ffmpegPath) Then
            context.Response.StatusCode = StatusCodes.Status500InternalServerError
            Await context.Response.WriteAsync("ffmpeg.exe was not found for browser transcoding.")
            Return
        End If

        Dim startSeconds = 0.0
        Double.TryParse(context.Request.Query("start").ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, startSeconds)
        startSeconds = Math.Max(0.0, startSeconds)

        context.Response.StatusCode = StatusCodes.Status200OK
        context.Response.ContentType = "video/mp4"
        context.Response.Headers.CacheControl = "no-store"

        Dim args As New StringBuilder()
        args.Append("-hide_banner -loglevel error ")
        If startSeconds > 0.05 Then
            args.Append("-ss ").Append(startSeconds.ToString("0.###", CultureInfo.InvariantCulture)).Append(" ")
        End If
        args.Append("-i """).Append(record.FilePath.Replace("""", String.Empty)).Append(""" ")
        args.Append("-map 0:v:0 -map 0:a:0? ")
        args.Append("-vf ""scale='min(1280,iw)':-2"" ")
        args.Append("-c:v libx264 -preset ultrafast -tune zerolatency -crf 23 -pix_fmt yuv420p ")
        args.Append("-c:a aac -b:a 128k -ac 2 ")
        args.Append("-movflags frag_keyframe+empty_moov+default_base_moof -f mp4 pipe:1")

        Dim startInfo As New ProcessStartInfo() With {
            .FileName = ffmpegPath,
            .Arguments = args.ToString(),
            .WorkingDirectory = AppContext.BaseDirectory,
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True
        }

        Using process As New Process() With {.StartInfo = startInfo}
            If Not process.Start() Then
                context.Response.StatusCode = StatusCodes.Status500InternalServerError
                Return
            End If

            ' Drain stderr asynchronously to prevent deadlock
            Dim stderrTask = process.StandardError.ReadToEndAsync()

            Try
                Using registration = context.RequestAborted.Register(
                    Sub()
                        Try
                            If Not process.HasExited Then
                                process.Kill(entireProcessTree:=True)
                            End If
                        Catch
                        End Try
                    End Sub)

                    Await process.StandardOutput.BaseStream.CopyToAsync(context.Response.Body, 65536, context.RequestAborted)
                    Await context.Response.Body.FlushAsync(context.RequestAborted)
                End Using
            Catch ex As OperationCanceledException
            Catch ex As IOException
            Finally
                Try
                    If Not process.HasExited Then
                        process.Kill(entireProcessTree:=True)
                    End If
                Catch
                End Try
            End Try
        End Using
    End Function

    Private Shared Function GetMimeType(filePath As String) As String
        Select Case Path.GetExtension(filePath).ToLowerInvariant()
            Case ".mp4"
                Return "video/mp4"
            Case ".mov"
                Return "video/quicktime"
            Case ".ts"
                Return "video/mp2t"
            Case ".mkv"
                Return "video/x-matroska"
            Case ".mxf"
                Return "application/mxf"
            Case Else
                Return "application/octet-stream"
        End Select
    End Function

    Private Shared Function BuildWebUiHtml() As String
        Return "<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8"" />
<meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
<title>FFmpeg Recorder - Media Browser</title>
<style>
  :root {
    --bg: #12151a;
    --panel: #1b2028;
    --panel-2: #232933;
    --border: #303846;
    --text: #e6ebf2;
    --muted: #98a4b5;
    --accent: #3b82f6;
    --accent-hover: #2563eb;
    --danger: #ef4444;
    --ok: #22c55e;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif;
    background: var(--bg); color: var(--text); font-size: 14px;
  }
  header {
    background: var(--panel); border-bottom: 1px solid var(--border);
    padding: 14px 20px; display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap;
  }
  header h1 { margin: 0; font-size: 18px; font-weight: 600; }
  .header-meta { display: flex; align-items: center; gap: 12px; color: var(--muted); font-size: 13px; }
  main { padding: 16px 20px; max-width: 100%; margin: 0 auto; }
  .filters {
    background: var(--panel); border: 1px solid var(--border); border-radius: 8px;
    padding: 12px; display: flex; flex-wrap: wrap; gap: 10px; align-items: end; margin-bottom: 14px;
  }
  .field { display: flex; flex-direction: column; gap: 4px; }
  .field label { font-size: 11px; color: var(--muted); text-transform: uppercase; letter-spacing: .04em; }
  input, select, button {
    background: var(--panel-2); color: var(--text); border: 1px solid var(--border);
    border-radius: 6px; padding: 7px 10px; font-size: 13px;
  }
  button { cursor: pointer; font-weight: 500; }
  button:hover { border-color: var(--accent); }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.primary:hover { background: var(--accent-hover); }
  button:disabled { opacity: 0.45; cursor: default; }
  .table-wrap {
    background: var(--panel); border: 1px solid var(--border); border-radius: 8px; overflow-x: auto;
  }
  table { width: 100%; border-collapse: collapse; }
  th, td { padding: 8px 10px; text-align: left; border-bottom: 1px solid var(--border); font-size: 13px; }
  td:nth-child(2) { word-break: break-word; min-width: 160px; }
  th { font-size: 11px; color: var(--muted); text-transform: uppercase; background: var(--panel-2); white-space: nowrap; }
  th:last-child, td:last-child {
    position: sticky; right: 0; background: var(--panel);
    box-shadow: -6px 0 10px rgba(0,0,0,0.22); white-space: nowrap;
  }
  th:last-child { background: var(--panel-2); }
  tr:hover td { background: rgba(255,255,255,0.03); }
  tr:hover td:last-child { background: #222832; }
  .badge {
    display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 11px; font-weight: 600;
    background: rgba(59,130,246,0.18); color: #93c5fd;
  }
  .badge.missing { background: rgba(239,68,68,0.18); color: #fca5a5; }
  .actions { display: flex; gap: 6px; }
  .actions button, .actions a {
    padding: 4px 9px; font-size: 12px; text-decoration: none;
    background: var(--panel-2); color: var(--text); border: 1px solid var(--border); border-radius: 5px;
  }
  .actions a:hover { border-color: var(--accent); }
  .pager {
    display: flex; align-items: center; justify-content: space-between; margin-top: 12px; color: var(--muted);
  }
  .modal-backdrop {
    position: fixed; inset: 0; background: rgba(0,0,0,0.75); display: none;
    align-items: center; justify-content: center; padding: 20px; z-index: 50;
  }
  .modal-backdrop.open { display: flex; }
  .modal {
    background: var(--panel); border: 1px solid var(--border); border-radius: 10px;
    width: min(1000px, 100%); max-height: 90vh; display: flex; flex-direction: column; overflow: hidden;
  }
  .modal-header {
    padding: 12px 16px; border-bottom: 1px solid var(--border);
    display: flex; align-items: center; justify-content: space-between; gap: 10px;
  }
  .modal-body { padding: 14px 16px; overflow: auto; }
  video { width: 100%; max-height: 65vh; background: #000; border-radius: 6px; }
  .seek-bar {
    margin-top: 10px; display: flex; align-items: center; gap: 10px; flex-wrap: wrap;
    background: var(--panel-2); padding: 8px 12px; border-radius: 6px;
  }
  .seek-bar input[type=range] { flex: 1; min-width: 180px; }
  .mi-table { width: 100%; border-collapse: collapse; font-size: 12px; }
  .mi-table td, .mi-table th { padding: 5px 8px; border-bottom: 1px solid var(--border); white-space: normal; }
  .empty { text-align: center; padding: 40px 16px; color: var(--muted); }
  .live-bar {
    display: flex; flex-wrap: wrap; gap: 8px; margin-bottom: 12px;
  }
  .chan-pill {
    background: var(--panel); border: 1px solid var(--border); border-radius: 8px;
    padding: 7px 12px; display: flex; align-items: center; gap: 8px; font-size: 12px;
  }
  .chan-pill.rec {
    border-color: rgba(239,68,68,0.65); background: rgba(239,68,68,0.1);
  }
  .dot {
    width: 8px; height: 8px; border-radius: 50%; background: var(--muted); flex-shrink: 0;
  }
  .dot.idle { background: var(--ok); }
  .dot.rec { background: var(--danger); box-shadow: 0 0 0 0 rgba(239,68,68,0.7); animation: pulse 1.4s infinite; }
  @keyframes pulse {
    0% { box-shadow: 0 0 0 0 rgba(239,68,68,0.7); }
    70% { box-shadow: 0 0 0 6px rgba(239,68,68,0); }
    100% { box-shadow: 0 0 0 0 rgba(239,68,68,0); }
  }
  .thumb-cell { width: 106px; padding: 6px 10px; }
  .thumb-box {
    width: 96px; height: 54px; border-radius: 4px; overflow: hidden;
    background: #0b0d10; border: 1px solid var(--border);
    display: flex; align-items: center; justify-content: center; cursor: pointer;
  }
  .thumb-box img { width: 100%; height: 100%; object-fit: cover; display: block; }
  .thumb-fallback { font-size: 11px; color: var(--muted); }
</style>
</head>
<body>
<header>
  <h1>FFmpeg Recorder &mdash; Media Catalog</h1>
  <div class=""header-meta"">
    <span id=""totalLabel"">0 clips</span>
    <button id=""rescanBtn"" class=""primary"" onclick=""triggerRescan()"">Rescan Disk</button>
  </div>
</header>
<main>
  <div id=""liveBar"" class=""live-bar""></div>
  <div class=""filters"">
    <div class=""field"">
      <label>Search</label>
      <input id=""searchInput"" type=""text"" placeholder=""Filename, codec..."" style=""width:210px"" />
    </div>
    <div class=""field"">
      <label>Source</label>
      <select id=""sourceSelect""><option value="""">All Sources</option></select>
    </div>
    <div class=""field"">
      <label>Profile</label>
      <select id=""profileSelect""><option value="""">All Profiles</option></select>
    </div>
    <div class=""field"">
      <label>From</label>
      <input id=""fromInput"" type=""date"" />
    </div>
    <div class=""field"">
      <label>To</label>
      <input id=""toInput"" type=""date"" />
    </div>
    <div class=""field"">
      <label>Sort</label>
      <select id=""sortSelect"">
        <option value=""recordedAt:desc"">Newest first</option>
        <option value=""recordedAt:asc"">Oldest first</option>
        <option value=""size:desc"">Largest first</option>
        <option value=""duration:desc"">Longest first</option>
        <option value=""filename:asc"">Filename A-Z</option>
      </select>
    </div>
    <div class=""field"" style=""flex-direction:row;align-items:center;gap:6px;padding-bottom:6px;"">
      <input id=""missingCheck"" type=""checkbox"" />
      <label for=""missingCheck"" style=""text-transform:none;font-size:13px;color:var(--text);"">Show missing</label>
    </div>
    <button class=""primary"" onclick=""resetAndLoad()"">Filter</button>
    <button onclick=""clearFilters()"">Reset</button>
  </div>

  <div class=""table-wrap"">
    <table>
      <thead>
        <tr>
          <th>Thumb</th>
          <th>File</th>
          <th>Source</th>
          <th>Profile</th>
          <th>Recorded</th>
          <th>Duration</th>
          <th>Video</th>
          <th>Audio</th>
          <th>Size</th>
          <th>Actions</th>
        </tr>
      </thead>
      <tbody id=""filesBody"">
        <tr><td colspan=""10"" class=""empty"">Loading...</td></tr>
      </tbody>
    </table>
  </div>

  <div class=""pager"">
    <span id=""pageInfo""></span>
    <div style=""display:flex;gap:8px;"">
      <button id=""prevBtn"" onclick=""changePage(-1)"">Previous</button>
      <button id=""nextBtn"" onclick=""changePage(1)"">Next</button>
    </div>
  </div>
</main>

<div id=""playerBackdrop"" class=""modal-backdrop"" onclick=""if(event.target===this)closePlayer()"">
  <div class=""modal"">
    <div class=""modal-header"">
      <strong id=""playerTitle"">Playback</strong>
      <button onclick=""closePlayer()"">Close</button>
    </div>
    <div class=""modal-body"">
      <video id=""videoEl"" controls autoplay playsinline></video>
      <div id=""seekPanel"" class=""seek-bar"" style=""display:none;"">
        <span id=""seekNotice"" style=""color:var(--muted);font-size:12px;"">Live transcode for browser playback. Jump to time:</span>
        <input id=""seekSlider"" type=""range"" min=""0"" max=""100"" value=""0"" oninput=""updateSeekLabel()"" />
        <span id=""seekTimeLabel"" style=""font-variant-numeric:tabular-nums;"">00:00</span>
        <button class=""primary"" onclick=""jumpToSeek()"">Jump</button>
      </div>
    </div>
  </div>
</div>

<div id=""infoBackdrop"" class=""modal-backdrop"" onclick=""if(event.target===this)closeInfo()"">
  <div class=""modal"">
    <div class=""modal-header"">
      <strong id=""infoTitle"">MediaInfo</strong>
      <button onclick=""closeInfo()"">Close</button>
    </div>
    <div class=""modal-body"" id=""infoBody"">Loading...</div>
  </div>
</div>

<script>
const pageSize = 50;
let currentOffset = 0;
let currentTotal = 0;
let currentPlayItem = null;

function fmtDuration(sec) {
  if (!sec || sec <= 0) return '-';
  const s = Math.floor(sec % 60);
  const m = Math.floor((sec / 60) % 60);
  const h = Math.floor(sec / 3600);
  const pad = n => String(n).padStart(2, '0');
  return h > 0 ? `${pad(h)}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}
function fmtBytes(b) {
  if (!b || b <= 0) return '0 B';
  const u = ['B','KB','MB','GB','TB'];
  let i = 0, v = b;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return `${v.toFixed(v >= 100 ? 0 : 1)} ${u[i]}`;
}
function esc(s) {
  return String(s ?? '').replace(/[&<>""']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','""':'&quot;',""'"":'&#39;'}[c]));
}

async function loadFiles() {
  const [sort, dir] = document.getElementById('sortSelect').value.split(':');
  const params = new URLSearchParams({
    search: document.getElementById('searchInput').value.trim(),
    source: document.getElementById('sourceSelect').value,
    profile: document.getElementById('profileSelect').value,
    from: document.getElementById('fromInput').value,
    to: document.getElementById('toInput').value,
    includeMissing: document.getElementById('missingCheck').checked ? 'true' : 'false',
    sort, dir,
    limit: String(pageSize),
    offset: String(currentOffset)
  });

  const res = await fetch('/api/files?' + params.toString());
  const data = await res.json();
  currentTotal = data.totalCount || 0;
  document.getElementById('totalLabel').textContent = `${currentTotal} clip${currentTotal === 1 ? '' : 's'}`;

  populateSelect('sourceSelect', data.sources || [], 'All Sources');
  populateSelect('profileSelect', data.profiles || [], 'All Profiles');

  const tbody = document.getElementById('filesBody');
  const items = data.items || [];
  if (!items.length) {
    tbody.innerHTML = '<tr><td colspan=""10"" class=""empty"">No recorded files found.</td></tr>';
  } else {
    tbody.innerHTML = items.map(item => {
      const dt = item.recordedAtUtc ? new Date(item.recordedAtUtc).toLocaleString() : '-';
      const resText = item.width && item.height ? `${item.width}x${item.height}` : '';
      const vidText = [item.videoCodec, resText, item.frameRate].filter(Boolean).join(' · ') || item.container || '-';
      const audText = item.audioTrackCount > 0 ? `${item.audioTrackCount}ch ${item.audioCodec || ''}`.trim() : '-';
      const missingBadge = item.existsOnDisk ? '' : ' <span class=""badge missing"">Missing</span>';
      const playDisabled = item.existsOnDisk ? '' : 'disabled';
      const thumbHtml = item.existsOnDisk
        ? `<div class=""thumb-box"" onclick='openPlayer(${JSON.stringify(item)})'><img src=""/api/files/${item.id}/thumbnail"" loading=""lazy"" onerror=""this.parentElement.innerHTML='<span class=thumb-fallback>No preview</span>'"" /></div>`
        : `<div class=""thumb-box""><span class=""thumb-fallback"">Missing</span></div>`;
      return `<tr>
        <td class=""thumb-cell"">${thumbHtml}</td>
        <td><strong>${esc(item.fileName)}</strong>${missingBadge}</td>
        <td><span class=""badge"">${esc(item.sourceName || '-')}</span></td>
        <td>${esc(item.profileName || '-')}</td>
        <td>${esc(dt)}</td>
        <td>${fmtDuration(item.durationSeconds)}</td>
        <td>${esc(vidText)}</td>
        <td>${esc(audText)}</td>
        <td>${fmtBytes(item.fileSizeBytes)}</td>
        <td class=""actions"">
          <button ${playDisabled} onclick='openPlayer(${JSON.stringify(item)})'>Play</button>
          <button ${playDisabled} onclick='openInfo(${item.id}, ${JSON.stringify(item.fileName)})'>Info</button>
          ${item.existsOnDisk ? `<a href=""/api/files/${item.id}/download"">Download</a>` : ''}
        </td>
      </tr>`;
    }).join('');
  }

  const start = currentTotal === 0 ? 0 : currentOffset + 1;
  const end = Math.min(currentOffset + items.length, currentTotal);
  document.getElementById('pageInfo').textContent = `Showing ${start}-${end} of ${currentTotal}`;
  document.getElementById('prevBtn').disabled = currentOffset <= 0;
  document.getElementById('nextBtn').disabled = currentOffset + pageSize >= currentTotal;
}

function populateSelect(id, values, allLabel) {
  const el = document.getElementById(id);
  const prev = el.value;
  el.innerHTML = `<option value="""">${allLabel}</option>` + values.map(v => `<option value=""${esc(v)}"">${esc(v)}</option>`).join('');
  if (values.includes(prev)) el.value = prev;
}

function resetAndLoad() { currentOffset = 0; loadFiles(); }
function clearFilters() {
  document.getElementById('searchInput').value = '';
  document.getElementById('sourceSelect').value = '';
  document.getElementById('profileSelect').value = '';
  document.getElementById('fromInput').value = '';
  document.getElementById('toInput').value = '';
  document.getElementById('missingCheck').checked = false;
  resetAndLoad();
}
function changePage(dir) {
  currentOffset = Math.max(0, currentOffset + dir * pageSize);
  loadFiles();
}

function openPlayer(item) {
  currentPlayItem = item;
  document.getElementById('playerTitle').textContent = item.fileName;
  const video = document.getElementById('videoEl');
  const isNativeMp4 = (item.fileName || '').toLowerCase().endsWith('.mp4');
  const seekPanel = document.getElementById('seekPanel');
  const slider = document.getElementById('seekSlider');
  if (!isNativeMp4 && item.durationSeconds > 1) {
    seekPanel.style.display = 'flex';
    slider.max = Math.max(1, Math.floor(item.durationSeconds - 1));
    slider.value = 0;
    updateSeekLabel();
  } else {
    seekPanel.style.display = 'none';
  }
  video.src = `/api/files/${item.id}/stream`;
  document.getElementById('playerBackdrop').classList.add('open');
}
function updateSeekLabel() {
  const sec = Number(document.getElementById('seekSlider').value || 0);
  document.getElementById('seekTimeLabel').textContent = fmtDuration(sec);
}
function jumpToSeek() {
  if (!currentPlayItem) return;
  const sec = Number(document.getElementById('seekSlider').value || 0);
  const video = document.getElementById('videoEl');
  video.src = `/api/files/${currentPlayItem.id}/stream?start=${sec}`;
  video.play().catch(() => {});
}
function closePlayer() {
  const video = document.getElementById('videoEl');
  video.pause();
  video.removeAttribute('src');
  video.load();
  currentPlayItem = null;
  document.getElementById('playerBackdrop').classList.remove('open');
}

async function openInfo(id, name) {
  document.getElementById('infoTitle').textContent = `MediaInfo — ${name}`;
  document.getElementById('infoBody').innerHTML = 'Loading...';
  document.getElementById('infoBackdrop').classList.add('open');
  const res = await fetch(`/api/files/${id}/mediainfo`);
  const data = await res.json();
  const rows = data.rows || [];
  if (!rows.length) {
    document.getElementById('infoBody').innerHTML = '<div class=""empty"">No MediaInfo available.</div>';
    return;
  }
  document.getElementById('infoBody').innerHTML = `<table class=""mi-table""><thead><tr><th>Section</th><th>Property</th><th>Value</th></tr></thead><tbody>` +
    rows.map(r => `<tr><td>${esc(r.section)}</td><td>${esc(r.property)}</td><td>${esc(r.value)}</td></tr>`).join('') +
    `</tbody></table>`;
}
function closeInfo() {
  document.getElementById('infoBackdrop').classList.remove('open');
}

async function triggerRescan() {
  const btn = document.getElementById('rescanBtn');
  btn.disabled = true;
  btn.textContent = 'Scanning...';
  try {
    await fetch('/api/rescan', { method: 'POST' });
    setTimeout(() => { loadFiles(); btn.disabled = false; btn.textContent = 'Rescan Disk'; }, 1200);
  } catch {
    btn.disabled = false; btn.textContent = 'Rescan Disk';
  }
}

let liveChannels = [];
let lastStatusFetchMs = 0;

function renderLiveBar() {
  const bar = document.getElementById('liveBar');
  if (!liveChannels.length) { bar.innerHTML = ''; return; }
  const extraSec = (Date.now() - lastStatusFetchMs) / 1000;
  bar.innerHTML = liveChannels.map(ch => {
    const isRec = !!ch.isRecording;
    const dotClass = isRec ? 'rec' : (ch.statusText === 'Idle' ? 'idle' : '');
    const elapsed = isRec ? fmtDuration((ch.elapsedSeconds || 0) + extraSec) : '';
    const stateLabel = isRec ? `REC ${elapsed}` : esc(ch.statusText || 'Idle');
    const sub = isRec && ch.profileName ? `<span style=""color:var(--muted)"">${esc(ch.profileName)}</span>` : '';
    return `<div class=""chan-pill ${isRec ? 'rec' : ''}"">
      <span class=""dot ${dotClass}""></span>
      <strong>${esc(ch.channel)}</strong>
      <span>${stateLabel}</span>
      ${sub}
    </div>`;
  }).join('');
}

async function loadLiveStatus() {
  try {
    const res = await fetch('/api/status');
    const data = await res.json();
    liveChannels = data.channels || [];
    lastStatusFetchMs = Date.now();
    renderLiveBar();
  } catch {}
}

document.getElementById('searchInput').addEventListener('keydown', e => { if (e.key === 'Enter') resetAndLoad(); });
loadLiveStatus();
setInterval(loadLiveStatus, 3000);
setInterval(renderLiveBar, 1000);
loadFiles();
</script>
</body>
</html>"
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        If disposed Then
            Return
        End If

        disposed = True

        Try
            serverCts.Cancel()
        Catch
        End Try

        If app IsNot Nothing Then
            Dim webApp = app
            app = Nothing

            Try
                Task.Run(
                    Async Function()
                        Try
                            Await webApp.StopAsync(CancellationToken.None)
                        Catch
                        End Try
                        Try
                            Await webApp.DisposeAsync()
                        Catch
                        End Try
                    End Function).Wait(1500)
            Catch
            End Try
        End If

        serverCts.Dispose()
    End Sub
End Class

