Imports System.ComponentModel
Imports System.Diagnostics
Imports System.IO
Imports System.Net
Imports System.Net.Sockets
Imports System.Text
Imports System.Threading.Tasks

Partial Public Class RecorderControl
    Private NotInheritable Class OperatorSettings
        Public Property DeviceName As String
        Public Property ProfileName As String
        Public Property RecordingModeName As String
        Public Property IntervalSeconds As Integer
        Public Property InputModeName As String
        Public Property PalAspectName As String
    End Class

    Private NotInheritable Class CpuSample
        Public Property TimestampUtc As DateTime
        Public Property ProcessorTime As TimeSpan
    End Class

    Public NotInheritable Class CpuUsageChangedEventArgs
        Inherits EventArgs

        Public Sub New(cpuUsagePercent As Double)
            Me.CpuUsagePercent = cpuUsagePercent
        End Sub

        Public ReadOnly Property CpuUsagePercent As Double
    End Class

    Private NotInheritable Class RecordingProfileDefinition
        Public Sub New(displayName As String, containerExtension As String, outputOptions As String, Optional videoFilter As String = Nothing, Optional useFfmbcFinalize As Boolean = False, Optional fileNameSuffix As String = Nothing, Optional useSonyCompatibleAudioLayout As Boolean = False)
            Me.DisplayName = displayName
            Me.ContainerExtension = containerExtension
            Me.OutputOptions = outputOptions
            Me.VideoFilter = videoFilter
            Me.UseFfmbcFinalize = useFfmbcFinalize
            Me.UseSonyCompatibleAudioLayout = useSonyCompatibleAudioLayout OrElse useFfmbcFinalize
            Me.FileNameSuffix = If(String.IsNullOrWhiteSpace(fileNameSuffix), displayName, fileNameSuffix)
        End Sub

        Public ReadOnly Property DisplayName As String
        Public ReadOnly Property ContainerExtension As String
        Public ReadOnly Property OutputOptions As String
        Public ReadOnly Property VideoFilter As String
        Public ReadOnly Property UseFfmbcFinalize As Boolean
        Public ReadOnly Property UseSonyCompatibleAudioLayout As Boolean
        Public ReadOnly Property FileNameSuffix As String

        Public ReadOnly Property SummaryText As String
            Get
                Return $"{DisplayName} {ContainerExtension.TrimStart("."c).ToUpperInvariant()}"
            End Get
        End Property

        Public Overrides Function ToString() As String
            Return DisplayName
        End Function
    End Class

    Private NotInheritable Class PendingFfmbcFinalizeSession
        Public Sub New(tempOutputFolder As String, finalOutputFolder As String)
            Me.TempOutputFolder = tempOutputFolder
            Me.FinalOutputFolder = finalOutputFolder
        End Sub

        Public ReadOnly Property TempOutputFolder As String
        Public ReadOnly Property FinalOutputFolder As String
    End Class

    Private Const DeckLinkInputModeAuto As String = "Auto"
    Private Const DeckLinkInputModeHd50 As String = "1080i50"
    Private Const DeckLinkInputModeUhd25 As String = "4K 2160p25"
    Private Const DeckLinkInputModeUhd50 As String = "4K 2160p50"
    Private Const DeckLinkInputModePal As String = "PAL"
    Private Const PalAspect4By3 As String = "4:3"
    Private Const PalAspect16By9 As String = "16:9"
    Private Const NoDeckLinkSourceName As String = "(None)"
    Private Const RecordingModeIntervalFiles As String = "Interval Record"
    Private Const RecordingModeSingleFile As String = "Infinite Record"

    Private Const PreviewWidth As Integer = 360
    Private Const PreviewHeight As Integer = 202
    Private Const PreviewMeterWidth As Integer = 20
    Private Const PreviewCompositeWidth As Integer = PreviewWidth + (PreviewMeterWidth * 2)
    Private Const PreviewFrameRate As Integer = 10
    Private Const LogHeight As Integer = 56
    Private Shared ReadOnly deviceReservationSync As New Object()
    Private Shared ReadOnly reservedDevices As New Dictionary(Of String, WeakReference(Of RecorderControl))(StringComparer.OrdinalIgnoreCase)

    Private ReadOnly xdcamHd422Profile As New RecordingProfileDefinition(
        "XDCAM HD422",
        ".mxf",
        "-c:v mpeg2video -pix_fmt yuv422p -b:v 50000k -minrate 50000k -maxrate 50000k -bufsize 17825792 -rc_init_occupancy 17825792 -g 12 -bf 2 -flags +ildct+ilme -top 1 -qmin 1 -qmax 12 -dc 10 -intra_vlc 1 -color_primaries bt709 -color_trc bt709 -colorspace bt709 -c:a pcm_s16le -ar 48000 -ac 2",
        fileNameSuffix:="XDCAM_HD422"
    )
    Private ReadOnly xdcamSonyCompatibleProfile As New RecordingProfileDefinition(
        "XDCAM Sony Compatible",
        ".mxf",
        "-c:v mpeg2video -pix_fmt yuv422p -b:v 50000k -minrate 50000k -maxrate 50000k -bufsize 17825792 -rc_init_occupancy 17825792 -g 12 -bf 2 -mpv_flags +strict_gop -sc_threshold 1000000000 -flags +ildct+ilme -top 1 -qmin 1 -qmax 12 -dc 10 -intra_vlc 1 -non_linear_quant 1 -tag:v xd5c -c:a pcm_s24le -ar 48000",
        useFfmbcFinalize:=False,
        fileNameSuffix:="XDCAM_Sony",
        useSonyCompatibleAudioLayout:=True
    )
    Private ReadOnly mp4HighResProfile As New RecordingProfileDefinition(
        "MP4 High Quality",
        ".mp4",
        "-c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p -profile:v high -movflags +faststart -c:a aac -b:a 192k -ar 48000 -ac 2",
        "bwdif=mode=send_frame:parity=auto:deint=all,scale=1920:1080:flags=lanczos,fps=25",
        fileNameSuffix:="MP4_High"
    )
    Private ReadOnly mp4LowResProfile As New RecordingProfileDefinition(
        "MP4 Low Bitrate",
        ".mp4",
        "-c:v libx264 -preset veryfast -crf 24 -pix_fmt yuv420p -profile:v high -movflags +faststart -c:a aac -b:a 128k -ar 48000 -ac 2",
        "bwdif=mode=send_frame:parity=auto:deint=all,scale=1920:1080:flags=lanczos,fps=25",
        fileNameSuffix:="MP4_Low"
    )
    Private ReadOnly tsH264HighProfile As New RecordingProfileDefinition(
        "TS H.264 High Quality",
        ".ts",
        "-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -profile:v high -c:a aac -b:a 192k -ar 48000 -ac 2",
        "bwdif=mode=send_frame:parity=auto:deint=all,scale=1920:1080:flags=lanczos,fps=25",
        fileNameSuffix:="TS_H264_High"
    )
    Private ReadOnly tsH264LowProfile As New RecordingProfileDefinition(
        "TS H.264 Low Bitrate",
        ".ts",
        "-c:v libx264 -preset veryfast -crf 25 -pix_fmt yuv420p -profile:v high -c:a aac -b:a 128k -ar 48000 -ac 2",
        "bwdif=mode=send_frame:parity=auto:deint=all,scale=1920:1080:flags=lanczos,fps=25",
        fileNameSuffix:="TS_H264_Low"
    )
    Private ReadOnly tsMpeg2Profile As New RecordingProfileDefinition(
        "TS MPEG-2 4:2:2 50M",
        ".ts",
        "-c:v mpeg2video -pix_fmt yuv422p -b:v 50000k -minrate 50000k -maxrate 50000k -bufsize 17825792 -g 12 -bf 2 -flags +ildct+ilme -top 1 -qmin 1 -qmax 12 -dc 10 -intra_vlc 1 -color_primaries bt709 -color_trc bt709 -colorspace bt709 -c:a mp2 -b:a 384k -ar 48000 -ac 2",
        fileNameSuffix:="TS_MPEG2_50M"
    )
    Private ReadOnly proResProxyProfile As New RecordingProfileDefinition(
        "ProRes Proxy (Small)",
        ".mov",
        "-c:v prores_ks -profile:v 0 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 400 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_Proxy"
    )
    Private ReadOnly proResLtProfile As New RecordingProfileDefinition(
        "ProRes LT (Light)",
        ".mov",
        "-c:v prores_ks -profile:v 1 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 1000 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_LT"
    )
    Private ReadOnly proRes422Profile As New RecordingProfileDefinition(
        "ProRes 422 (Medium)",
        ".mov",
        "-c:v prores_ks -profile:v 2 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 1600 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_422"
    )
    Private ReadOnly proRes422HqProfile As New RecordingProfileDefinition(
        "ProRes 422 HQ (High)",
        ".mov",
        "-c:v prores_ks -profile:v 3 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 2400 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_422_HQ"
    )
    Private ReadOnly mp44kH264NvencProfile As New RecordingProfileDefinition(
        "MP4 4K H.264 (NVENC)",
        ".mp4",
        "-c:v h264_nvenc -preset p4 -cq 22 -pix_fmt yuv420p -r 25 -movflags +faststart -c:a aac -b:a 256k -ar 48000 -ac 2",
        fileNameSuffix:="4K_H264_NVENC"
    )
    Private ReadOnly mp44kHevcNvencProfile As New RecordingProfileDefinition(
        "MP4 4K HEVC (NVENC)",
        ".mp4",
        "-c:v hevc_nvenc -preset p4 -cq 24 -pix_fmt yuv420p -r 25 -movflags +faststart -c:a aac -b:a 256k -ar 48000 -ac 2",
        fileNameSuffix:="4K_HEVC_NVENC"
    )
    Private ReadOnly mp44kH264CpuProfile As New RecordingProfileDefinition(
        "MP4 4K H.264 (CPU)",
        ".mp4",
        "-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -profile:v high -r 25 -movflags +faststart -c:a aac -b:a 256k -ar 48000 -ac 2",
        fileNameSuffix:="4K_H264_CPU"
    )
    Private ReadOnly mp44kHevcCpuProfile As New RecordingProfileDefinition(
        "MP4 4K HEVC (CPU)",
        ".mp4",
        "-c:v libx265 -preset veryfast -crf 24 -pix_fmt yuv420p -r 25 -movflags +faststart -c:a aac -b:a 256k -ar 48000 -ac 2",
        fileNameSuffix:="4K_HEVC_CPU"
    )
    Private ReadOnly proRes4k422Profile As New RecordingProfileDefinition(
        "ProRes 4K 422",
        ".mov",
        "-c:v prores_ks -profile:v 2 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 1600 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_4K_422"
    )
    Private ReadOnly proRes4k422HqProfile As New RecordingProfileDefinition(
        "ProRes 4K 422 HQ",
        ".mov",
        "-c:v prores_ks -profile:v 3 -pix_fmt yuv422p10le -vendor apl0 -bits_per_mb 2400 -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="ProRes_4K_422_HQ"
    )
    Private ReadOnly dnxhd36Profile As New RecordingProfileDefinition(
        "DNxHD 36 (Proxy)",
        ".mxf",
        "-c:v dnxhd -b:v 36M -pix_fmt yuv422p -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="DNxHD_36"
    )
    Private ReadOnly dnxhd120Profile As New RecordingProfileDefinition(
        "DNxHD 120 (Standard)",
        ".mxf",
        "-c:v dnxhd -b:v 120M -pix_fmt yuv422p -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="DNxHD_120"
    )
    Private ReadOnly dnxhd185Profile As New RecordingProfileDefinition(
        "DNxHD 185 (High)",
        ".mxf",
        "-c:v dnxhd -b:v 185M -pix_fmt yuv422p -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="DNxHD_185"
    )
    Private ReadOnly dnxhd185xProfile As New RecordingProfileDefinition(
        "DNxHD 185x (10-bit)",
        ".mxf",
        "-c:v dnxhd -b:v 185M -pix_fmt yuv422p10le -c:a pcm_s16le -ar 48000",
        fileNameSuffix:="DNxHD_185x"
    )

    Private ReadOnly previewPictureBox As New PictureBox()
    Private ReadOnly previewStateLabel As New Label()
    Private ReadOnly statusValueLabel As New Label()
    Private ReadOnly recorderStatusStrip As New Panel()
    Private ReadOnly recordingElapsedLabel As New Label()
    Private ReadOnly deviceComboBox As New ComboBox()
    Private ReadOnly deviceValueLabel As New Label()
    Private ReadOnly intervalLabel As New Label()
    Private ReadOnly intervalUpDown As New NumericUpDown()
    Private ReadOnly recordingModeComboBox As New ComboBox()
    Private ReadOnly profileComboBox As New ComboBox()
    Private ReadOnly inputModeComboBox As New ComboBox()
    Private ReadOnly palAspectComboBox As New ComboBox()
    Private ReadOnly recordButton As New Button()
    Private ReadOnly stopButton As New Button()
    Private ReadOnly includeInRecordAllCheckBox As New CheckBox()
    Private ReadOnly openOutputFolderButton As New Button()
    Private ReadOnly logTextBox As New TextBox()
    Private ReadOnly recordingPreviewRetryTimer As New Timer() With {.Interval = 250}
    Private ReadOnly audioMonitorRetryTimer As New Timer() With {.Interval = 500}
    Private ReadOnly ffmbcFinalizeTimer As New Timer() With {.Interval = 1000}
    Private ReadOnly cpuUsageTimer As New Timer() With {.Interval = 1000}

    Private WithEvents captureRunner As FfmpegProcessRunner
    Private WithEvents previewRunner As PreviewFrameReader
    Private WithEvents recordingPreviewReader As NetworkPreviewReader
    Private WithEvents audioMonitorRunner As FfmpegProcessRunner
    Private audioMonitorPort As Integer
    Private recordingPreviewPort As Integer
    Private suppressDeviceSelectionChanged As Boolean
    Private suppressSettingsSave As Boolean
    Private cameraNameValue As String = "CAM1"
    Private settingsKeyValue As String
    Private savedDeviceName As String = "DeckLink SDI 4K"
    Private reservedDeviceName As String
    Private speakerMonitorEnabledValue As Boolean
    Private currentCpuUsagePercentValue As Double
    Private lastCpuSamples As New Dictionary(Of Integer, CpuSample)()
    Private hasLoadedOnce As Boolean
    Private hasDisposedResources As Boolean
    Private darkModeEnabledValue As Boolean
    Private recordingStartedAtUtc As DateTime?
    Private deckLinkInputAvailableValue As Boolean = True
    Private deckLinkUnavailableReason As String = "No free DeckLink input available"
    Private liveProfileNameValue As String = "XDCAM HD422"
    Private liveRecordingModeValue As String = RecordingModeIntervalFiles
    Private savedInputModeValue As String = DeckLinkInputModeAuto
    Private savedPalAspectValue As String = PalAspect4By3
    Private isFinalizingRecordingValue As Boolean
    Private isStoppingCaptureValue As Boolean
    Private currentRecordingUsesFfmbcFinalize As Boolean
    Private currentRecordingTempOutputFolder As String
    Private currentRecordingFinalOutputFolder As String
    Private ReadOnly ffmbcFinalizeSync As New Object()
    Private ReadOnly ffmbcProcessedTempFiles As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly ffmbcProcessingTempFiles As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly pendingFfmbcFinalizeSessions As New List(Of PendingFfmbcFinalizeSession)()
    Private ffmbcBackgroundFinalizeTask As Task(Of String)

    Public Event CpuUsageChanged As EventHandler(Of CpuUsageChangedEventArgs)

    <Browsable(True), DesignerSerializationVisibility(DesignerSerializationVisibility.Visible), DefaultValue("CAM1")>
    Public Property CameraName As String
        Get
            Return cameraNameValue
        End Get
        Set(value As String)
            cameraNameValue = If(String.IsNullOrWhiteSpace(value), "CAM1", value.Trim())
            UpdateStaticInfo()
        End Set
    End Property

    <Browsable(True), DesignerSerializationVisibility(DesignerSerializationVisibility.Visible), DefaultValue("")>
    Public Property SettingsKey As String
        Get
            Return settingsKeyValue
        End Get
        Set(value As String)
            settingsKeyValue = If(value, String.Empty).Trim()
        End Set
    End Property

    Public ReadOnly Property CurrentCpuUsagePercent As Double
        Get
            Return currentCpuUsagePercentValue
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property DarkModeEnabled As Boolean
        Get
            Return darkModeEnabledValue
        End Get
        Set(value As Boolean)
            If darkModeEnabledValue = value Then
                Return
            End If

            darkModeEnabledValue = value
            ApplyThemeColors()
        End Set
    End Property

    Public Function GetLiveStatusSnapshot() As LiveRecorderChannelStatus
        Dim isRec = captureRunner IsNot Nothing
        Dim startedAt = recordingStartedAtUtc
        Dim elapsed = If(isRec AndAlso startedAt.HasValue, Math.Max(0.0, (DateTime.UtcNow - startedAt.Value).TotalSeconds), 0.0)
        Dim statusText = If(isRec, "Recording", If(deckLinkInputAvailableValue, "Idle", "No Input"))

        Return New LiveRecorderChannelStatus With {
            .Channel = GetRecordingPrefix(),
            .IsRecording = isRec,
            .StatusText = statusText,
            .ProfileName = If(liveProfileNameValue, String.Empty),
            .RecordingMode = If(liveRecordingModeValue, String.Empty),
            .StartedAtUtc = startedAt,
            .ElapsedSeconds = elapsed
        }
    End Function

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property IsRecording As Boolean
        Get
            Return captureRunner IsNot Nothing
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property HasAvailableDeckLinkInput As Boolean
        Get
            Return deckLinkInputAvailableValue
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property IncludeInRecordAll As Boolean
        Get
            Return includeInRecordAllCheckBox.Checked
        End Get
        Set(value As Boolean)
            includeInRecordAllCheckBox.Checked = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property OutputFolderPath As String
        Get
            Return RecordingDirectorySettings.GetRecorderRecordingDirectory(GetRecordingPrefix())
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property AvailableProfileNames As IReadOnlyList(Of String)
        Get
            Return profileComboBox.Items.Cast(Of Object)().
                Select(Function(item) item.ToString()).
                ToArray()
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedProfileName As String
        Get
            Return GetSelectedRecordingProfile().DisplayName
        End Get
        Set(value As String)
            If String.IsNullOrWhiteSpace(value) Then
                Return
            End If

            Dim matchingProfile = profileComboBox.Items.
                Cast(Of Object)().
                Select(Function(item) TryCast(item, RecordingProfileDefinition)).
                FirstOrDefault(Function(profile) profile IsNot Nothing AndAlso String.Equals(profile.DisplayName, value, StringComparison.OrdinalIgnoreCase))

            If matchingProfile Is Nothing Then
                Return
            End If

            profileComboBox.SelectedItem = matchingProfile
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property AvailableRecordingModeNames As IReadOnlyList(Of String)
        Get
            Return recordingModeComboBox.Items.Cast(Of Object)().
                Select(Function(item) item.ToString()).
                ToArray()
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedRecordingModeName As String
        Get
            Return GetSelectedRecordingModeName()
        End Get
        Set(value As String)
            If String.IsNullOrWhiteSpace(value) Then
                Return
            End If

            Dim normalizedValue = NormalizeRecordingModeName(value)
            Dim matchingItem = recordingModeComboBox.Items.
                Cast(Of Object)().
                Select(Function(item) item.ToString()).
                FirstOrDefault(Function(item) String.Equals(item, normalizedValue, StringComparison.OrdinalIgnoreCase))

            If String.IsNullOrWhiteSpace(matchingItem) Then
                Return
            End If

            recordingModeComboBox.SelectedItem = matchingItem
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property AvailableInputModeNames As IReadOnlyList(Of String)
        Get
            Return inputModeComboBox.Items.Cast(Of Object)().
                Select(Function(item) item.ToString()).
                ToArray()
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedInputModeName As String
        Get
            Return GetSelectedInputModeName()
        End Get
        Set(value As String)
            If String.IsNullOrWhiteSpace(value) Then
                Return
            End If

            Dim matchingItem = inputModeComboBox.Items.
                Cast(Of Object)().
                Select(Function(item) item.ToString()).
                FirstOrDefault(Function(item) String.Equals(item, value, StringComparison.OrdinalIgnoreCase))

            If String.IsNullOrWhiteSpace(matchingItem) Then
                Return
            End If

            inputModeComboBox.SelectedItem = matchingItem
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property AvailablePalAspectNames As IReadOnlyList(Of String)
        Get
            Return palAspectComboBox.Items.Cast(Of Object)().
                Select(Function(item) item.ToString()).
                ToArray()
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedPalAspectName As String
        Get
            Return GetSelectedPalAspectName()
        End Get
        Set(value As String)
            If String.IsNullOrWhiteSpace(value) Then
                Return
            End If

            Dim matchingItem = palAspectComboBox.Items.
                Cast(Of Object)().
                Select(Function(item) item.ToString()).
                FirstOrDefault(Function(item) String.Equals(item, value, StringComparison.OrdinalIgnoreCase))

            If String.IsNullOrWhiteSpace(matchingItem) Then
                Return
            End If

            palAspectComboBox.SelectedItem = matchingItem
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property ClipIntervalSeconds As Integer
        Get
            Return GetSelectedClipDurationSeconds()
        End Get
        Set(value As Integer)
            Dim clampedValue = Math.Max(CInt(intervalUpDown.Minimum), Math.Min(CInt(intervalUpDown.Maximum), value))
            intervalUpDown.Value = clampedValue
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SpeakerMonitorEnabled As Boolean
        Get
            Return speakerMonitorEnabledValue
        End Get
        Set(value As Boolean)
            If speakerMonitorEnabledValue = value Then
                Return
            End If

            speakerMonitorEnabledValue = value

            If Not hasLoadedOnce Then
                Return
            End If

            StopAudioMonitorRetry()

            If Not speakerMonitorEnabledValue Then
                TearDownAudioMonitor(fast:=True)
            End If

            If captureRunner Is Nothing Then
                StopIdlePreview("Updating audio listen...", fast:=True)
                StartIdlePreview()
                Return
            End If

            If speakerMonitorEnabledValue Then
                AppendLog("Audio listen selection will apply to the next recording or preview restart.")
            End If
        End Set
    End Property

    Public Sub StartRecordingRequested()
        StartRecording(Me, EventArgs.Empty)
    End Sub

    Public Sub StopRecordingRequested()
        StopRecording(Me, EventArgs.Empty)
    End Sub

    Public Sub New()
        InitializeComponent()
        InitializeOperatorUi()
        InitializeDeckLinkSelector()
        ApplyThemeColors()
        UpdateStaticInfo()
        UpdateUiState(False)
        AddHandler recordingPreviewRetryTimer.Tick, AddressOf OnRecordingPreviewRetryTick
        AddHandler audioMonitorRetryTimer.Tick, AddressOf OnAudioMonitorRetryTick
        AddHandler ffmbcFinalizeTimer.Tick, AddressOf OnFfmbcFinalizeTimerTick
        AddHandler cpuUsageTimer.Tick, AddressOf OnCpuUsageTimerTick
        AddHandler Load, AddressOf RecorderControl_Load
    End Sub

    Protected Overrides Sub OnBackColorChanged(e As EventArgs)
        MyBase.OnBackColorChanged(e)
        ApplyThemeColors()
    End Sub

    Private Sub InitializeOperatorUi()
        SuspendLayout()

        AutoScaleMode = AutoScaleMode.Font
        Margin = New Padding(0)
        Size = New Size(470, 392)
        MinimumSize = Size

        Dim rootLayout As New TableLayoutPanel() With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 2,
            .Padding = New Padding(8),
            .RowCount = 3
        }
        rootLayout.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 6))
        rootLayout.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
        rootLayout.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        rootLayout.RowStyles.Add(New RowStyle(SizeType.Absolute, PreviewHeight))
        rootLayout.RowStyles.Add(New RowStyle(SizeType.Absolute, LogHeight))

        recorderStatusStrip.Dock = DockStyle.Fill
        recorderStatusStrip.Margin = New Padding(0, 0, 8, 0)

        rootLayout.Controls.Add(recorderStatusStrip, 0, 0)
        rootLayout.SetRowSpan(recorderStatusStrip, 3)
        rootLayout.Controls.Add(BuildActionPanel(), 1, 0)
        rootLayout.Controls.Add(BuildPreviewGroup(), 1, 1)
        rootLayout.Controls.Add(BuildLogGroup(), 1, 2)

        Controls.Add(rootLayout)
        ResumeLayout(True)
    End Sub

    Private Function BuildActionPanel() As Control
        Dim panel As New TableLayoutPanel() With {
            .Dock = DockStyle.Top,
            .ColumnCount = 1,
            .RowCount = 3,
            .AutoSize = True,
            .Margin = New Padding(0, 0, 0, 8)
        }
        panel.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        panel.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        panel.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        panel.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))

        Dim headerRow As New TableLayoutPanel() With {
            .AutoSize = True,
            .ColumnCount = 5,
            .RowCount = 1,
            .Dock = DockStyle.Fill,
            .Margin = New Padding(0)
        }
        headerRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        headerRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        headerRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        headerRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        headerRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        headerRow.RowStyles.Add(New RowStyle(SizeType.AutoSize))

        statusValueLabel.AutoEllipsis = True
        statusValueLabel.AutoSize = False
        statusValueLabel.Text = "Idle"
        statusValueLabel.ForeColor = Color.DarkGreen
        statusValueLabel.Anchor = AnchorStyles.Left
        statusValueLabel.Margin = New Padding(0, 4, 8, 0)
        statusValueLabel.Size = New Size(54, 23)
        statusValueLabel.TextAlign = ContentAlignment.MiddleLeft

        profileComboBox.DropDownStyle = ComboBoxStyle.DropDownList
        profileComboBox.Width = 190
        profileComboBox.DropDownWidth = 300
        profileComboBox.Anchor = AnchorStyles.Left
        profileComboBox.Margin = New Padding(0, 3, 8, 3)
        profileComboBox.Items.AddRange(New Object() {
            xdcamHd422Profile,
            xdcamSonyCompatibleProfile,
            mp4HighResProfile,
            mp4LowResProfile,
            tsH264HighProfile,
            tsH264LowProfile,
            tsMpeg2Profile,
            mp44kH264NvencProfile,
            mp44kHevcNvencProfile,
            mp44kH264CpuProfile,
            mp44kHevcCpuProfile,
            proRes4k422Profile,
            proRes4k422HqProfile,
            proResProxyProfile,
            proResLtProfile,
            proRes422Profile,
            proRes422HqProfile,
            dnxhd36Profile,
            dnxhd120Profile,
            dnxhd185Profile,
            dnxhd185xProfile
        })
        profileComboBox.SelectedItem = xdcamHd422Profile
        AddHandler profileComboBox.SelectedIndexChanged, AddressOf OnProfileChanged

        recordingModeComboBox.DropDownStyle = ComboBoxStyle.DropDownList
        recordingModeComboBox.Width = 120
        recordingModeComboBox.Anchor = AnchorStyles.Left
        recordingModeComboBox.Margin = New Padding(0, 3, 8, 3)
        recordingModeComboBox.Items.AddRange(New Object() {
            RecordingModeIntervalFiles,
            RecordingModeSingleFile
        })
        recordingModeComboBox.SelectedItem = RecordingModeIntervalFiles
        AddHandler recordingModeComboBox.SelectedIndexChanged, AddressOf OnRecordingModeChanged

        intervalLabel.AutoSize = True
        intervalLabel.Text = "Sec"
        intervalLabel.Anchor = AnchorStyles.Left
        intervalLabel.Margin = New Padding(0, 6, 4, 6)

        intervalUpDown.Minimum = 1
        intervalUpDown.Maximum = 3600
        intervalUpDown.Value = 10
        intervalUpDown.Width = 50
        intervalUpDown.Anchor = AnchorStyles.Left
        intervalUpDown.Margin = New Padding(0, 3, 0, 3)
        AddHandler intervalUpDown.ValueChanged, AddressOf OnIntervalValueChanged

        Dim inputRow As New TableLayoutPanel() With {
            .AutoSize = True,
            .ColumnCount = 6,
            .RowCount = 1,
            .Dock = DockStyle.Fill,
            .Margin = New Padding(0, 2, 0, 0)
        }
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        inputRow.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
        inputRow.RowStyles.Add(New RowStyle(SizeType.AutoSize))

        Dim inputModeLabel As New Label() With {
            .AutoSize = True,
            .Text = "Input",
            .Anchor = AnchorStyles.Left,
            .Margin = New Padding(0, 6, 6, 6)
        }

        inputModeComboBox.DropDownStyle = ComboBoxStyle.DropDownList
        inputModeComboBox.Width = 120
        inputModeComboBox.Anchor = AnchorStyles.Left
        inputModeComboBox.Margin = New Padding(0, 3, 12, 3)
        inputModeComboBox.Items.AddRange(New Object() {
            DeckLinkInputModeHd50,
            DeckLinkInputModeUhd25,
            DeckLinkInputModeUhd50,
            DeckLinkInputModePal,
            DeckLinkInputModeAuto
        })
        inputModeComboBox.SelectedItem = DeckLinkInputModeAuto
        AddHandler inputModeComboBox.SelectedIndexChanged, AddressOf OnInputModeChanged

        Dim palAspectLabel As New Label() With {
            .AutoSize = True,
            .Text = "PAL Aspect",
            .Anchor = AnchorStyles.Left,
            .Margin = New Padding(0, 6, 6, 6)
        }

        palAspectComboBox.DropDownStyle = ComboBoxStyle.DropDownList
        palAspectComboBox.Width = 90
        palAspectComboBox.Anchor = AnchorStyles.Left
        palAspectComboBox.Margin = New Padding(0, 3, 8, 3)
        palAspectComboBox.Items.AddRange(New Object() {
            PalAspect4By3,
            PalAspect16By9
        })
        palAspectComboBox.SelectedItem = PalAspect4By3
        AddHandler palAspectComboBox.SelectedIndexChanged, AddressOf OnPalAspectChanged

        Dim deviceRow As New TableLayoutPanel() With {
            .AutoSize = True,
            .ColumnCount = 5,
            .RowCount = 1,
            .Dock = DockStyle.Fill,
            .Margin = New Padding(0, 4, 0, 0)
        }
        deviceRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        deviceRow.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 170.0F))
        deviceRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        deviceRow.ColumnStyles.Add(New ColumnStyle(SizeType.AutoSize))
        deviceRow.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100.0F))
        deviceRow.RowStyles.Add(New RowStyle(SizeType.AutoSize))

        Dim deviceLabel As New Label() With {
            .AutoSize = True,
            .Text = "DeckLink",
            .Anchor = AnchorStyles.Left,
            .Margin = New Padding(0, 6, 6, 6)
        }

        deviceComboBox.DropDownStyle = ComboBoxStyle.DropDownList
        deviceComboBox.Dock = DockStyle.Fill
        deviceComboBox.Width = 170
        deviceComboBox.Margin = New Padding(0, 3, 8, 3)
        AddHandler deviceComboBox.SelectedIndexChanged, AddressOf OnDeviceChanged

        recordButton.Text = "Record"
        recordButton.AutoSize = False
        recordButton.Size = New Size(76, 28)
        recordButton.Font = New Font(recordButton.Font, FontStyle.Bold)
        recordButton.Margin = New Padding(0, 0, 4, 0)
        recordButton.Anchor = AnchorStyles.Left

        stopButton.Text = "Stop"
        stopButton.AutoSize = False
        stopButton.Size = New Size(64, 28)
        stopButton.Margin = New Padding(0, 0, 4, 0)
        stopButton.Anchor = AnchorStyles.Left

        includeInRecordAllCheckBox.AutoSize = True
        includeInRecordAllCheckBox.Checked = True
        includeInRecordAllCheckBox.CheckState = CheckState.Checked
        includeInRecordAllCheckBox.Text = "Record All"
        includeInRecordAllCheckBox.Anchor = AnchorStyles.Left
        includeInRecordAllCheckBox.Margin = New Padding(8, 5, 0, 0)

        recordingElapsedLabel.AutoSize = False
        recordingElapsedLabel.Font = New Font("Segoe UI", 9.0F, FontStyle.Bold)
        recordingElapsedLabel.Text = "REC 00:00:00"
        recordingElapsedLabel.Visible = False
        recordingElapsedLabel.Size = New Size(104, 22)
        recordingElapsedLabel.MinimumSize = recordingElapsedLabel.Size
        recordingElapsedLabel.MaximumSize = recordingElapsedLabel.Size
        recordingElapsedLabel.TextAlign = ContentAlignment.MiddleLeft
        recordingElapsedLabel.Anchor = AnchorStyles.Left
        recordingElapsedLabel.Margin = New Padding(0, 4, 0, 0)

        AddHandler recordButton.Click, AddressOf StartRecording
        AddHandler stopButton.Click, AddressOf StopRecording

        headerRow.Controls.Add(statusValueLabel, 0, 0)
        headerRow.Controls.Add(profileComboBox, 1, 0)
        headerRow.Controls.Add(recordingModeComboBox, 2, 0)
        headerRow.Controls.Add(intervalLabel, 3, 0)
        headerRow.Controls.Add(intervalUpDown, 4, 0)

        inputRow.Controls.Add(inputModeLabel, 0, 0)
        inputRow.Controls.Add(inputModeComboBox, 1, 0)
        inputRow.Controls.Add(palAspectLabel, 2, 0)
        inputRow.Controls.Add(palAspectComboBox, 3, 0)
        inputRow.Controls.Add(recordingElapsedLabel, 4, 0)

        deviceRow.Controls.Add(deviceLabel, 0, 0)
        deviceRow.Controls.Add(deviceComboBox, 1, 0)
        deviceRow.Controls.Add(recordButton, 2, 0)
        deviceRow.Controls.Add(stopButton, 3, 0)
        deviceRow.Controls.Add(includeInRecordAllCheckBox, 4, 0)

        panel.Controls.Add(headerRow, 0, 0)
        panel.Controls.Add(inputRow, 0, 1)
        panel.Controls.Add(deviceRow, 0, 2)
        UpdateRecordingModeUiState()
        UpdatePalAspectUiState()

        Return panel
    End Function

    Private Function BuildPreviewGroup() As Control
        Dim previewPanel As New Panel() With {
            .Dock = DockStyle.Fill,
            .Padding = New Padding(0),
            .Margin = New Padding(0)
        }

        Dim layout As New TableLayoutPanel() With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 1,
            .Padding = New Padding(0),
            .Margin = New Padding(0)
        }
        layout.RowStyles.Add(New RowStyle(SizeType.Percent, 100.0F))

        previewStateLabel.AutoSize = True
        previewStateLabel.Text = "Preview starting..."
        previewStateLabel.ForeColor = Color.DarkOrange
        previewStateLabel.Margin = New Padding(0)
        previewStateLabel.Visible = False

        previewPictureBox.Size = New Size(PreviewCompositeWidth, PreviewHeight)
        previewPictureBox.MinimumSize = previewPictureBox.Size
        previewPictureBox.MaximumSize = previewPictureBox.Size
        previewPictureBox.Anchor = AnchorStyles.None
        previewPictureBox.Margin = New Padding(0)
        previewPictureBox.BackColor = Color.Black
        previewPictureBox.SizeMode = PictureBoxSizeMode.Zoom
        previewPictureBox.BorderStyle = BorderStyle.FixedSingle

        layout.Controls.Add(previewPictureBox, 0, 0)

        previewPanel.Controls.Add(layout)
        Return previewPanel
    End Function

    Private Function BuildLogGroup() As Control
        Dim logPanel As New Panel() With {
            .Dock = DockStyle.Fill,
            .Padding = New Padding(0),
            .Margin = New Padding(0)
        }

        logTextBox.Dock = DockStyle.Fill
        logTextBox.Multiline = True
        logTextBox.ReadOnly = True
        logTextBox.ScrollBars = ScrollBars.Vertical
        logTextBox.Font = New Font("Consolas", 8.5F)
        logTextBox.BorderStyle = BorderStyle.FixedSingle

        logPanel.Controls.Add(logTextBox)
        Return logPanel
    End Function

    Private Sub ApplyThemeColors()
        If Controls.Count = 0 Then
            Return
        End If

        Dim textColor = If(darkModeEnabledValue, Color.FromArgb(232, 236, 240), SystemColors.ControlText)
        Dim mutedTextColor = If(darkModeEnabledValue, Color.FromArgb(182, 189, 196), Color.DimGray)
        Dim inputBackground = If(darkModeEnabledValue, Color.FromArgb(36, 39, 44), SystemColors.Window)
        Dim inputForeground = If(darkModeEnabledValue, Color.FromArgb(245, 247, 250), SystemColors.WindowText)
        Dim logBackground = If(darkModeEnabledValue, Color.FromArgb(20, 22, 25), SystemColors.Window)

        ApplyThemeColorsRecursive(Me, textColor, inputBackground, inputForeground, logBackground)
        deviceValueLabel.ForeColor = mutedTextColor
        recordingElapsedLabel.ForeColor = Color.FromArgb(230, 73, 73)
        UpdateRecorderStatusAccent()
    End Sub

    Private Sub ApplyThemeColorsRecursive(parentControl As Control, textColor As Color, inputBackground As Color, inputForeground As Color, logBackground As Color)
        For Each childControl As Control In parentControl.Controls
            If TypeOf childControl Is TableLayoutPanel OrElse TypeOf childControl Is Panel OrElse TypeOf childControl Is Label Then
                childControl.BackColor = BackColor
            End If

            If TypeOf childControl Is Label AndAlso childControl IsNot statusValueLabel AndAlso childControl IsNot previewStateLabel Then
                childControl.ForeColor = textColor
            ElseIf TypeOf childControl Is CheckBox Then
                childControl.BackColor = BackColor
                childControl.ForeColor = textColor
            ElseIf TypeOf childControl Is ComboBox OrElse TypeOf childControl Is NumericUpDown Then
                childControl.BackColor = inputBackground
                childControl.ForeColor = inputForeground
            ElseIf TypeOf childControl Is TextBox Then
                childControl.BackColor = logBackground
                childControl.ForeColor = inputForeground
            ElseIf TypeOf childControl Is Button Then
                Dim button = DirectCast(childControl, Button)
                button.UseVisualStyleBackColor = Not darkModeEnabledValue
                button.BackColor = If(darkModeEnabledValue, Color.FromArgb(61, 66, 73), SystemColors.Control)
                button.ForeColor = If(darkModeEnabledValue, Color.FromArgb(245, 247, 250), SystemColors.ControlText)
                button.FlatStyle = If(darkModeEnabledValue, FlatStyle.Flat, FlatStyle.Standard)
                If darkModeEnabledValue Then
                    button.FlatAppearance.BorderColor = Color.FromArgb(90, 96, 104)
                End If
            End If

            If childControl.HasChildren Then
                ApplyThemeColorsRecursive(childControl, textColor, inputBackground, inputForeground, logBackground)
            End If
        Next
    End Sub

    Private Sub RecorderControl_Load(sender As Object, e As EventArgs)
        If hasLoadedOnce Then
            Return
        End If

        hasLoadedOnce = True

        If Not File.Exists(GetSettingsFilePath()) Then
            savedDeviceName = GetPreferredDefaultDeviceName()
        End If

        LoadOperatorSettings()
        InitializeDeckLinkSelector()
        Dim hasDeckLinkDevices = LoadDeckLinkDevices()
        Dim hasExclusiveDevice = hasDeckLinkDevices AndAlso EnsureExclusiveDeviceSelection(saveIfSelectionChanged:=True)

        If Not hasDeckLinkDevices Then
            SetDeckLinkAvailability(False, "No DeckLink card detected")
        End If

        UpdateStaticInfo()

        If hasExclusiveDevice Then
            StartIdlePreview()
        End If

        cpuUsageTimer.Start()
    End Sub

    Private Sub UpdateStaticInfo()
        liveProfileNameValue = GetSelectedRecordingProfile().DisplayName
        liveRecordingModeValue = GetSelectedRecordingModeName()

        If Not deckLinkInputAvailableValue Then
            deviceValueLabel.Text = $"{GetRecordingPrefix()} | {deckLinkUnavailableReason}"
            Return
        End If

        Dim options = CreateDefaultOptions()
        Dim recordingModeText = If(options.UseIntervalSegments, $"{options.ClipDurationSeconds} s interval", "single file")

        deviceValueLabel.Text = $"{GetRecordingPrefix()} | {options.DeviceName} | {GetSelectedInputSummaryText()} | {recordingModeText} | {GetSelectedRecordingProfile().SummaryText} | L/R dBFS"
    End Sub

    Private Function CreateDefaultOptions() As RecorderOptions
        Dim selectedProfile = GetSelectedRecordingProfile()

        Return New RecorderOptions With {
            .FfmpegPath = ResolveFfmpegPath(),
            .DeviceName = GetSelectedDeckLinkDeviceName(),
            .FormatCode = GetSelectedDeckLinkFormatCode(),
            .AudioInput = "embedded",
            .Channels = If(selectedProfile.UseSonyCompatibleAudioLayout, 8, 2),
            .OutputFolder = OutputFolderPath,
            .FilePrefix = GetRecordingPrefix(),
            .FileNameSuffix = selectedProfile.FileNameSuffix,
            .ClipDurationSeconds = GetSelectedClipDurationSeconds(),
            .ContainerExtension = selectedProfile.ContainerExtension,
            .VideoFilter = BuildSelectedRecordingVideoFilter(selectedProfile),
            .PreviewVideoFilter = BuildSelectedPreviewVideoFilter(),
            .OutputOptions = selectedProfile.OutputOptions,
            .UseSonyCompatibleAudioLayout = selectedProfile.UseSonyCompatibleAudioLayout,
            .UseIntervalSegments = IsIntervalRecordingModeSelected()
        }
    End Function

    Private Function GetSelectedRecordingProfile() As RecordingProfileDefinition
        Return If(TryCast(profileComboBox.SelectedItem, RecordingProfileDefinition), xdcamHd422Profile)
    End Function

    Private Function GetSelectedRecordingModeName() As String
        Return If(TryCast(recordingModeComboBox.SelectedItem, String), RecordingModeIntervalFiles)
    End Function

    Private Function IsIntervalRecordingModeSelected() As Boolean
        Return String.Equals(GetSelectedRecordingModeName(), RecordingModeIntervalFiles, StringComparison.OrdinalIgnoreCase)
    End Function

    Private Shared Function NormalizeRecordingModeName(value As String) As String
        If String.Equals(value, "Single File", StringComparison.OrdinalIgnoreCase) Then
            Return RecordingModeSingleFile
        End If

        If String.Equals(value, "Interval Files", StringComparison.OrdinalIgnoreCase) Then
            Return RecordingModeIntervalFiles
        End If

        Return If(String.IsNullOrWhiteSpace(value), RecordingModeIntervalFiles, value.Trim())
    End Function

    Private Shared Function NormalizeInputModeName(value As String) As String
        If String.Equals(value, "4K UHD 25p", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(value, "2160p25", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(value, "4k25", StringComparison.OrdinalIgnoreCase) Then
            Return DeckLinkInputModeUhd25
        End If

        If String.Equals(value, "4K UHD 50p", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(value, "2160p50", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(value, "4k50", StringComparison.OrdinalIgnoreCase) Then
            Return DeckLinkInputModeUhd50
        End If

        Return value
    End Function

    Private Function GetSelectedInputModeName() As String
        Return If(TryCast(inputModeComboBox.SelectedItem, String), DeckLinkInputModeAuto)
    End Function

    Private Function GetSelectedPalAspectName() As String
        Return If(TryCast(palAspectComboBox.SelectedItem, String), PalAspect4By3)
    End Function

    Private Function GetSelectedDeckLinkFormatCode() As String
        Select Case GetSelectedInputModeName()
            Case DeckLinkInputModePal
                Return "pal"
            Case DeckLinkInputModeUhd25
                Return "4k25"
            Case DeckLinkInputModeUhd50
                Return "4k50"
            Case DeckLinkInputModeAuto
                Return Nothing
            Case Else
                Return "Hi50"
        End Select
    End Function

    Private Function GetSelectedDeckLinkDeviceName() As String
        Dim selectedDeviceName = GetSelectedDeviceName()

        If String.Equals(selectedDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If

        Return selectedDeviceName
    End Function

    Private Function GetSelectedInputSummaryText() As String
        Select Case GetSelectedInputModeName()
            Case DeckLinkInputModePal
                Return $"PAL {GetSelectedPalAspectName()} -> HD"
            Case DeckLinkInputModeAuto
                Return $"Auto ({GetSelectedPalAspectName()} PAL -> HD)"
            Case DeckLinkInputModeUhd25
                Return DeckLinkInputModeUhd25
            Case DeckLinkInputModeUhd50
                Return DeckLinkInputModeUhd50
            Case Else
                Return DeckLinkInputModeHd50
        End Select
    End Function

    Private Function BuildSelectedPreviewVideoFilter() As String
        Select Case GetSelectedInputModeName()
            Case DeckLinkInputModePal
                Return $"setsar=sar={GetPalSarValue()}"
            Case DeckLinkInputModeAuto
                Return $"setsar=sar={GetConditionalPalSarExpression()}"
            Case Else
                Return Nothing
        End Select
    End Function

    Private Function BuildSelectedRecordingVideoFilter(selectedProfile As RecordingProfileDefinition) As String
        Dim inputModeName = GetSelectedInputModeName()

        If String.Equals(inputModeName, DeckLinkInputModeHd50, StringComparison.OrdinalIgnoreCase) Then
            Return selectedProfile.VideoFilter
        End If

        If String.Equals(inputModeName, DeckLinkInputModeUhd25, StringComparison.OrdinalIgnoreCase) Then
            If UsesProgressiveHdRecordingFilter(selectedProfile) Then
                Return "scale=1920:1080:flags=lanczos,fps=25"
            End If

            If IsHdOnlyProfile(selectedProfile) Then
                Return "scale=1920:1080:flags=lanczos"
            End If

            If String.Equals(selectedProfile.ContainerExtension, ".mp4", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(selectedProfile.ContainerExtension, ".ts", StringComparison.OrdinalIgnoreCase) Then
                Return "fps=25"
            End If

            Return selectedProfile.VideoFilter
        End If

        If String.Equals(inputModeName, DeckLinkInputModeUhd50, StringComparison.OrdinalIgnoreCase) Then
            If UsesProgressiveHdRecordingFilter(selectedProfile) Then
                Return "scale=1920:1080:flags=lanczos,fps=50"
            End If

            If IsHdOnlyProfile(selectedProfile) Then
                Return "scale=1920:1080:flags=lanczos"
            End If

            If String.Equals(selectedProfile.ContainerExtension, ".mp4", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(selectedProfile.ContainerExtension, ".ts", StringComparison.OrdinalIgnoreCase) Then
                Return "fps=50"
            End If

            Return selectedProfile.VideoFilter
        End If

        Dim sourceSarExpression = If(String.Equals(inputModeName, DeckLinkInputModeAuto, StringComparison.OrdinalIgnoreCase), GetConditionalPalSarExpression(), GetPalSarValue())

        If UsesProgressiveHdRecordingFilter(selectedProfile) Then
            Return String.Join(",",
                $"setsar=sar={sourceSarExpression}",
                "bwdif=mode=send_frame:parity=auto:deint=all",
                "scale=1920:1080:flags=lanczos:force_original_aspect_ratio=decrease",
                "pad=1920:1080:(ow-iw)/2:(oh-ih)/2",
                "setsar=1",
                "fps=25")
        End If

        Return String.Join(",",
            $"setsar=sar={sourceSarExpression}",
            "scale=1920:1080:flags=lanczos:interl=1:force_original_aspect_ratio=decrease",
            "pad=1920:1080:(ow-iw)/2:(oh-ih)/2",
            "setsar=1")
    End Function

    Private Function IsHdOnlyProfile(selectedProfile As RecordingProfileDefinition) As Boolean
        Return Object.ReferenceEquals(selectedProfile, xdcamHd422Profile) OrElse
            Object.ReferenceEquals(selectedProfile, xdcamSonyCompatibleProfile) OrElse
            Object.ReferenceEquals(selectedProfile, tsMpeg2Profile) OrElse
            Object.ReferenceEquals(selectedProfile, dnxhd36Profile) OrElse
            Object.ReferenceEquals(selectedProfile, dnxhd120Profile) OrElse
            Object.ReferenceEquals(selectedProfile, dnxhd185Profile) OrElse
            Object.ReferenceEquals(selectedProfile, dnxhd185xProfile)
    End Function

    Private Function UsesProgressiveHdRecordingFilter(selectedProfile As RecordingProfileDefinition) As Boolean
        Return Object.ReferenceEquals(selectedProfile, mp4HighResProfile) OrElse
            Object.ReferenceEquals(selectedProfile, mp4LowResProfile) OrElse
            Object.ReferenceEquals(selectedProfile, tsH264HighProfile) OrElse
            Object.ReferenceEquals(selectedProfile, tsH264LowProfile)
    End Function

    Private Function GetPalSarValue() As String
        If String.Equals(GetSelectedPalAspectName(), PalAspect16By9, StringComparison.OrdinalIgnoreCase) Then
            Return "64/45"
        End If

        Return "16/15"
    End Function

    Private Function GetConditionalPalSarExpression() As String
        Return $"if(lte(h\,576)\,{GetPalSarValue()}\,1)"
    End Function

    Private Function GetPreferredDefaultDeviceName() As String
        Select Case GetRecordingPrefix().ToUpperInvariant()
            Case "CAM2"
                Return "DeckLink Duo (1)"
            Case "CAM3"
                Return "DeckLink Duo (2)"
            Case "CAM4"
                Return "DeckLink Duo (3)"
            Case Else
                Return "DeckLink SDI 4K"
        End Select
    End Function

    Private Function GetRecordingPrefix() As String
        Return SanitizeFileToken(CameraName, "CAM1")
    End Function

    Private Function GetSettingsStorageKey() As String
        Return SanitizeFileToken(If(String.IsNullOrWhiteSpace(SettingsKey), CameraName, SettingsKey), "CAM1")
    End Function

    Private Shared Function SanitizeFileToken(value As String, fallbackValue As String) As String
        Dim safeValue = If(String.IsNullOrWhiteSpace(value), fallbackValue, value.Trim())

        For Each invalidCharacter In Path.GetInvalidFileNameChars()
            safeValue = safeValue.Replace(invalidCharacter, "_"c)
        Next

        Return If(String.IsNullOrWhiteSpace(safeValue), fallbackValue, safeValue)
    End Function

    Private Function GetSettingsFilePath() As String
        Dim settingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FfmpegRecorder")
        Return Path.Combine(settingsDirectory, $"settings-{GetSettingsStorageKey()}.txt")
    End Function

    Private Sub LoadOperatorSettings()
        Dim settingsFilePath = GetSettingsFilePath()

        If Not File.Exists(settingsFilePath) Then
            Return
        End If

        Dim loadedSettings As New OperatorSettings With {
            .DeviceName = GetPreferredDefaultDeviceName(),
            .ProfileName = xdcamHd422Profile.DisplayName,
            .RecordingModeName = RecordingModeIntervalFiles,
            .IntervalSeconds = 10,
            .InputModeName = DeckLinkInputModeAuto,
            .PalAspectName = PalAspect4By3
        }

        For Each rawLine In File.ReadAllLines(settingsFilePath)
            If String.IsNullOrWhiteSpace(rawLine) Then
                Continue For
            End If

            Dim separatorIndex = rawLine.IndexOf("="c)

            If separatorIndex <= 0 Then
                Continue For
            End If

            Dim key = rawLine.Substring(0, separatorIndex).Trim()
            Dim value = rawLine.Substring(separatorIndex + 1).Trim()

            Select Case key
                Case "device"
                    If Not String.IsNullOrWhiteSpace(value) Then
                        loadedSettings.DeviceName = value
                    End If
                Case "profile"
                    If Not String.IsNullOrWhiteSpace(value) Then
                        loadedSettings.ProfileName = value
                    End If
                Case "recordingMode", "mode"
                    If Not String.IsNullOrWhiteSpace(value) Then
                        loadedSettings.RecordingModeName = value
                    End If
                Case "interval"
                    Dim parsedInterval As Integer

                    If Integer.TryParse(value, parsedInterval) Then
                        loadedSettings.IntervalSeconds = parsedInterval
                    End If
                Case "inputMode"
                    If Not String.IsNullOrWhiteSpace(value) Then
                        loadedSettings.InputModeName = value
                    End If
                Case "palAspect"
                    If Not String.IsNullOrWhiteSpace(value) Then
                        loadedSettings.PalAspectName = value
                    End If
            End Select
        Next

        ApplyOperatorSettings(loadedSettings)
    End Sub

    Private Sub ApplyOperatorSettings(settings As OperatorSettings)
        suppressSettingsSave = True

        Try
            savedDeviceName = If(String.IsNullOrWhiteSpace(settings.DeviceName), GetPreferredDefaultDeviceName(), settings.DeviceName)
            savedInputModeValue = If(String.IsNullOrWhiteSpace(settings.InputModeName), DeckLinkInputModeAuto, NormalizeInputModeName(settings.InputModeName))
            savedPalAspectValue = If(String.IsNullOrWhiteSpace(settings.PalAspectName), PalAspect4By3, settings.PalAspectName)

            Dim selectedRecordingMode = NormalizeRecordingModeName(settings.RecordingModeName)
            Dim clampedInterval = Math.Max(CInt(intervalUpDown.Minimum), Math.Min(CInt(intervalUpDown.Maximum), settings.IntervalSeconds))
            recordingModeComboBox.SelectedItem = If(recordingModeComboBox.Items.Contains(selectedRecordingMode), selectedRecordingMode, RecordingModeIntervalFiles)
            intervalUpDown.Value = clampedInterval

            Dim selectedProfile As RecordingProfileDefinition = Nothing

            For Each item As Object In profileComboBox.Items
                Dim profile = TryCast(item, RecordingProfileDefinition)

                If profile IsNot Nothing AndAlso String.Equals(profile.DisplayName, settings.ProfileName, StringComparison.OrdinalIgnoreCase) Then
                    selectedProfile = profile
                    Exit For
                End If
            Next

            profileComboBox.SelectedItem = If(selectedProfile, xdcamHd422Profile)
            inputModeComboBox.SelectedItem = If(inputModeComboBox.Items.Contains(savedInputModeValue), savedInputModeValue, DeckLinkInputModeAuto)
            palAspectComboBox.SelectedItem = If(palAspectComboBox.Items.Contains(savedPalAspectValue), savedPalAspectValue, PalAspect4By3)
            UpdateRecordingModeUiState()
            UpdatePalAspectUiState()
        Finally
            suppressSettingsSave = False
        End Try
    End Sub

    Private Sub SaveOperatorSettings()
        If suppressSettingsSave Then
            Return
        End If

        Dim settingsFilePath = GetSettingsFilePath()
        Dim settingsDirectory = Path.GetDirectoryName(settingsFilePath)

        If Not String.IsNullOrWhiteSpace(settingsDirectory) Then
            Directory.CreateDirectory(settingsDirectory)
        End If

        savedDeviceName = GetSelectedDeviceName()
        savedInputModeValue = GetSelectedInputModeName()
        savedPalAspectValue = GetSelectedPalAspectName()

        Dim lines = {
            $"device={savedDeviceName}",
            $"profile={GetSelectedRecordingProfile().DisplayName}",
            $"recordingMode={GetSelectedRecordingModeName()}",
            $"interval={GetSelectedClipDurationSeconds()}",
            $"inputMode={GetSelectedInputModeName()}",
            $"palAspect={GetSelectedPalAspectName()}"
        }

        File.WriteAllLines(settingsFilePath, lines)
    End Sub

    Private Sub InitializeDeckLinkSelector()
        suppressDeviceSelectionChanged = True
        deviceComboBox.Items.Clear()
        deviceComboBox.Items.Add(NoDeckLinkSourceName)

        If Not String.IsNullOrWhiteSpace(savedDeviceName) AndAlso deviceComboBox.Items.IndexOf(savedDeviceName) < 0 Then
            deviceComboBox.Items.Add(savedDeviceName)
        End If

        Dim targetDeviceName = If(String.IsNullOrWhiteSpace(savedDeviceName), NoDeckLinkSourceName, savedDeviceName)
        deviceComboBox.SelectedItem = targetDeviceName

        If deviceComboBox.SelectedIndex < 0 Then
            deviceComboBox.SelectedItem = NoDeckLinkSourceName
        End If

        suppressDeviceSelectionChanged = False
    End Sub

    Private Function LoadDeckLinkDevices() As Boolean
        Dim ffmpegPath = ResolveFfmpegPath()
        Dim deviceNames = GetDeckLinkDeviceNames(ffmpegPath)
        Dim preferredDeviceName = GetPreferredDefaultDeviceName()
        Dim selectedDeviceName = savedDeviceName

        suppressDeviceSelectionChanged = True
        deviceComboBox.BeginUpdate()

        Try
            deviceComboBox.Items.Clear()
            deviceComboBox.Items.Add(NoDeckLinkSourceName)

            For Each deviceName In deviceNames
                deviceComboBox.Items.Add(deviceName)
            Next

            Dim targetDeviceName = selectedDeviceName

            If String.IsNullOrWhiteSpace(targetDeviceName) OrElse deviceComboBox.Items.IndexOf(targetDeviceName) < 0 Then
                targetDeviceName = If(deviceComboBox.Items.IndexOf(preferredDeviceName) >= 0, preferredDeviceName, NoDeckLinkSourceName)
            End If

            deviceComboBox.SelectedItem = targetDeviceName
        Finally
            deviceComboBox.EndUpdate()
            suppressDeviceSelectionChanged = False
        End Try

        UpdateStaticInfo()
        Return deviceNames.Count > 0
    End Function

    Private Function EnsureExclusiveDeviceSelection(Optional saveIfSelectionChanged As Boolean = False, Optional allowSwap As Boolean = False, Optional keepCurrentReservationOnFailure As Boolean = False) As Boolean
        Dim selectedDeviceName = GetSelectedDeckLinkDeviceName()

        If String.IsNullOrWhiteSpace(selectedDeviceName) Then
            ReleaseReservedDevice()
            SetDeckLinkAvailability(False, "Source set to None")
            Return False
        End If

        If TryReserveSelectedDevice(selectedDeviceName) Then
            savedDeviceName = GetSelectedDeviceName()
            SetDeckLinkAvailability(True)
            Return True
        End If

        If allowSwap Then
            Dim swapHandled = False

            If TrySwapReservedDeviceSelection(selectedDeviceName, swapHandled) Then
                SetDeckLinkAvailability(True)
                Return True
            End If

            If swapHandled Then
                Return False
            End If
        End If

        Dim replacementDeviceName = FindAvailableDeviceName(selectedDeviceName)

        If String.IsNullOrWhiteSpace(replacementDeviceName) Then
            AppendLog($"No free DeckLink input is available for {GetRecordingPrefix()}.")

            If Not keepCurrentReservationOnFailure Then
                ReleaseReservedDevice()
                SetDeckLinkAvailability(False, "No free DeckLink input available")
            End If

            Return False
        End If

        suppressDeviceSelectionChanged = True

        Try
            deviceComboBox.SelectedItem = replacementDeviceName
        Finally
            suppressDeviceSelectionChanged = False
        End Try

        savedDeviceName = replacementDeviceName
        TryReserveSelectedDevice(replacementDeviceName)
        SetDeckLinkAvailability(True)
        UpdateStaticInfo()

        If saveIfSelectionChanged Then
            SaveOperatorSettings()
        End If

        AppendLog($"{selectedDeviceName} is already assigned to another camera panel. Switched to {replacementDeviceName}.")
        Return True
    End Function

    Private Function FindAvailableDeviceName(conflictingDeviceName As String) As String
        Dim candidateDeviceNames As New List(Of String)()

        AddCandidateDeviceName(candidateDeviceNames, GetPreferredDefaultDeviceName())
        AddCandidateDeviceName(candidateDeviceNames, savedDeviceName)

        For Each item As Object In deviceComboBox.Items
            AddCandidateDeviceName(candidateDeviceNames, TryCast(item, String))
        Next

        For Each candidateDeviceName In candidateDeviceNames
            If String.Equals(candidateDeviceName, conflictingDeviceName, StringComparison.OrdinalIgnoreCase) Then
                Continue For
            End If

            If IsDeviceAvailable(candidateDeviceName) Then
                Return candidateDeviceName
            End If
        Next

        Return Nothing
    End Function

    Private Sub AddCandidateDeviceName(candidateDeviceNames As IList(Of String), candidateDeviceName As String)
        If String.IsNullOrWhiteSpace(candidateDeviceName) Then
            Return
        End If

        For Each existingDeviceName In candidateDeviceNames
            If String.Equals(existingDeviceName, candidateDeviceName, StringComparison.OrdinalIgnoreCase) Then
                Return
            End If
        Next

        candidateDeviceNames.Add(candidateDeviceName)
    End Sub

    Private Function TryReserveSelectedDevice(deviceName As String) As Boolean
        If String.IsNullOrWhiteSpace(deviceName) Then
            Return False
        End If

        SyncLock deviceReservationSync
            CleanupReservedDevices()

            Dim existingReservation As WeakReference(Of RecorderControl) = Nothing

            If reservedDevices.TryGetValue(deviceName, existingReservation) Then
                Dim owner As RecorderControl = Nothing

                If existingReservation.TryGetTarget(owner) AndAlso owner IsNot Nothing AndAlso Not Object.ReferenceEquals(owner, Me) Then
                    Return False
                End If
            End If

            ReleaseReservedDeviceInternal()
            reservedDevices(deviceName) = New WeakReference(Of RecorderControl)(Me)
            reservedDeviceName = deviceName
            Return True
        End SyncLock
    End Function

    Private Function IsDeviceAvailable(deviceName As String) As Boolean
        If String.IsNullOrWhiteSpace(deviceName) Then
            Return False
        End If

        SyncLock deviceReservationSync
            CleanupReservedDevices()

            Dim existingReservation As WeakReference(Of RecorderControl) = Nothing

            If reservedDevices.TryGetValue(deviceName, existingReservation) Then
                Dim owner As RecorderControl = Nothing

                Return Not existingReservation.TryGetTarget(owner) OrElse owner Is Nothing OrElse Object.ReferenceEquals(owner, Me)
            End If

            Return True
        End SyncLock
    End Function

    Private Shared Function GetReservedDeviceOwner(deviceName As String) As RecorderControl
        If String.IsNullOrWhiteSpace(deviceName) Then
            Return Nothing
        End If

        SyncLock deviceReservationSync
            CleanupReservedDevices()

            Dim existingReservation As WeakReference(Of RecorderControl) = Nothing

            If reservedDevices.TryGetValue(deviceName, existingReservation) Then
                Dim owner As RecorderControl = Nothing

                If existingReservation.TryGetTarget(owner) Then
                    Return owner
                End If
            End If

            Return Nothing
        End SyncLock
    End Function

    Private Function TrySwapReservedDeviceSelection(selectedDeviceName As String, ByRef swapHandled As Boolean) As Boolean
        Dim owner = GetReservedDeviceOwner(selectedDeviceName)

        If owner Is Nothing OrElse Object.ReferenceEquals(owner, Me) Then
            swapHandled = False
            Return False
        End If

        swapHandled = True

        If owner.captureRunner IsNot Nothing Then
            AppendLog($"Cannot swap to {selectedDeviceName} because {owner.GetRecordingPrefix()} is recording.")
            Return False
        End If

        Dim previousDeviceName = reservedDeviceName
        Dim ownerReplacementDeviceName = If(String.IsNullOrWhiteSpace(previousDeviceName), NoDeckLinkSourceName, previousDeviceName)

        SyncLock deviceReservationSync
            CleanupReservedDevices()

            ReleaseReservedDeviceInternal()
            owner.ReleaseReservedDeviceInternal()

            If Not String.IsNullOrWhiteSpace(previousDeviceName) Then
                reservedDevices(previousDeviceName) = New WeakReference(Of RecorderControl)(owner)
                owner.reservedDeviceName = previousDeviceName
            Else
                owner.reservedDeviceName = Nothing
            End If

            reservedDevices(selectedDeviceName) = New WeakReference(Of RecorderControl)(Me)
            reservedDeviceName = selectedDeviceName
        End SyncLock

        owner.ApplyDeviceSelectionAfterSwap(ownerReplacementDeviceName, GetRecordingPrefix())
        AppendLog($"Swapped sources with {owner.GetRecordingPrefix()}: now using {selectedDeviceName}.")
        Return True
    End Function

    Private Sub ApplyDeviceSelectionAfterSwap(newDeviceName As String, requestedByPrefix As String)
        If InvokeRequired Then
            BeginInvoke(New Action(Of String, String)(AddressOf ApplyDeviceSelectionAfterSwap), newDeviceName, requestedByPrefix)
            Return
        End If

        Dim targetDeviceName = If(String.IsNullOrWhiteSpace(newDeviceName), NoDeckLinkSourceName, newDeviceName)

        suppressDeviceSelectionChanged = True

        Try
            If deviceComboBox.Items.IndexOf(NoDeckLinkSourceName) < 0 Then
                deviceComboBox.Items.Insert(0, NoDeckLinkSourceName)
            End If

            If Not String.Equals(targetDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase) AndAlso deviceComboBox.Items.IndexOf(targetDeviceName) < 0 Then
                deviceComboBox.Items.Add(targetDeviceName)
            End If

            deviceComboBox.SelectedItem = targetDeviceName
        Finally
            suppressDeviceSelectionChanged = False
        End Try

        savedDeviceName = targetDeviceName
        TearDownAudioMonitor(fast:=True)

        If captureRunner Is Nothing Then
            If String.Equals(targetDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase) Then
                StopIdlePreview("Source set to None.", fast:=True)
            Else
                StopIdlePreview("Switching device...", fast:=True)
                StartIdlePreview()
            End If
        End If

        SetDeckLinkAvailability(Not String.Equals(targetDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase), If(String.Equals(targetDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase), "Source set to None", "Ready"))
        UpdateStaticInfo()
        SaveOperatorSettings()

        If String.Equals(targetDeviceName, NoDeckLinkSourceName, StringComparison.OrdinalIgnoreCase) Then
            AppendLog($"Source released after {requestedByPrefix} requested a swap.")
        Else
            AppendLog($"Source changed to {targetDeviceName} after {requestedByPrefix} requested a swap.")
        End If
    End Sub

    Private Shared Sub CleanupReservedDevices()
        Dim deviceNamesToRemove As New List(Of String)()

        For Each entry In reservedDevices
            Dim owner As RecorderControl = Nothing

            If Not entry.Value.TryGetTarget(owner) OrElse owner Is Nothing Then
                deviceNamesToRemove.Add(entry.Key)
            End If
        Next

        For Each deviceNameToRemove In deviceNamesToRemove
            reservedDevices.Remove(deviceNameToRemove)
        Next
    End Sub

    Private Sub ReleaseReservedDevice()
        SyncLock deviceReservationSync
            ReleaseReservedDeviceInternal()
        End SyncLock
    End Sub

    Private Sub ReleaseReservedDeviceInternal()
        If String.IsNullOrWhiteSpace(reservedDeviceName) Then
            Return
        End If

        Dim existingReservation As WeakReference(Of RecorderControl) = Nothing

        If reservedDevices.TryGetValue(reservedDeviceName, existingReservation) Then
            Dim owner As RecorderControl = Nothing

            If Not existingReservation.TryGetTarget(owner) OrElse owner Is Nothing OrElse Object.ReferenceEquals(owner, Me) Then
                reservedDevices.Remove(reservedDeviceName)
            End If
        End If

        reservedDeviceName = Nothing
    End Sub

    Private Function GetDeckLinkDeviceNames(ffmpegPath As String) As List(Of String)
        Dim deviceNames As New List(Of String)()

        If Not File.Exists(ffmpegPath) Then
            Return deviceNames
        End If

        Dim startInfo As New ProcessStartInfo() With {
            .FileName = ffmpegPath,
            .Arguments = "-hide_banner -sources decklink",
            .WorkingDirectory = AppContext.BaseDirectory,
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True
        }

        Using process As New Process() With {.StartInfo = startInfo}
            Dim outputBuilder As New StringBuilder()

            process.Start()
            outputBuilder.AppendLine(process.StandardOutput.ReadToEnd())
            outputBuilder.AppendLine(process.StandardError.ReadToEnd())

            If Not process.WaitForExit(3000) Then
                process.Kill(True)
                Return deviceNames
            End If

            Dim lines = outputBuilder.ToString().Split({ControlChars.Cr, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)

            For Each rawLine In lines
                Dim startBracket = rawLine.IndexOf("["c)
                Dim endBracket = rawLine.IndexOf("]"c, startBracket + 1)

                If startBracket < 0 OrElse endBracket <= startBracket Then
                    Continue For
                End If

                Dim deviceName = rawLine.Substring(startBracket + 1, endBracket - startBracket - 1).Trim()

                Dim alreadyAdded = False

                For Each existingDeviceName In deviceNames
                    If String.Equals(existingDeviceName, deviceName, StringComparison.OrdinalIgnoreCase) Then
                        alreadyAdded = True
                        Exit For
                    End If
                Next

                If Not String.IsNullOrWhiteSpace(deviceName) AndAlso Not alreadyAdded Then
                    deviceNames.Add(deviceName)
                End If
            Next
        End Using

        Return deviceNames
    End Function

    Private Function GetSelectedDeviceName() As String
        Dim selectedDevice = TryCast(deviceComboBox.SelectedItem, String)

        If Not String.IsNullOrWhiteSpace(selectedDevice) Then
            Return selectedDevice
        End If

        Return If(String.IsNullOrWhiteSpace(savedDeviceName), NoDeckLinkSourceName, savedDeviceName)
    End Function

    Private Function GetSelectedClipDurationSeconds() As Integer
        If intervalUpDown Is Nothing Then
            Return 10
        End If

        Return Decimal.ToInt32(intervalUpDown.Value)
    End Function

    Private Sub UpdateRecordingModeUiState()
        Dim showInterval = IsIntervalRecordingModeSelected()
        intervalLabel.Visible = showInterval
        intervalUpDown.Visible = showInterval
        intervalUpDown.Enabled = captureRunner Is Nothing AndAlso showInterval
    End Sub

    Private Sub UpdatePalAspectUiState()
        Dim selectedMode = GetSelectedInputModeName()
        Dim shouldEnablePalAspect = String.Equals(selectedMode, DeckLinkInputModePal, StringComparison.OrdinalIgnoreCase) OrElse
            String.Equals(selectedMode, DeckLinkInputModeAuto, StringComparison.OrdinalIgnoreCase)
        palAspectComboBox.Enabled = shouldEnablePalAspect AndAlso captureRunner Is Nothing
    End Sub

    Private Sub RefreshIdlePreviewForInputSettingChange(statusMessage As String)
        If suppressSettingsSave OrElse Not hasLoadedOnce OrElse captureRunner IsNot Nothing Then
            Return
        End If

        TearDownAudioMonitor(fast:=True)
        StopIdlePreview(statusMessage, fast:=True)

        If deckLinkInputAvailableValue Then
            StartIdlePreview()
        End If
    End Sub

    Private Sub OnIntervalValueChanged(sender As Object, e As EventArgs)
        UpdateStaticInfo()
        SaveOperatorSettings()
    End Sub

    Private Sub OnRecordingModeChanged(sender As Object, e As EventArgs)
        UpdateRecordingModeUiState()
        UpdateStaticInfo()
        SaveOperatorSettings()
    End Sub

    Private Sub OnProfileChanged(sender As Object, e As EventArgs)
        UpdateStaticInfo()
        SaveOperatorSettings()
    End Sub

    Private Sub OnInputModeChanged(sender As Object, e As EventArgs)
        savedInputModeValue = GetSelectedInputModeName()
        UpdatePalAspectUiState()
        UpdateStaticInfo()
        SaveOperatorSettings()
        RefreshIdlePreviewForInputSettingChange("Updating input mode...")
    End Sub

    Private Sub OnPalAspectChanged(sender As Object, e As EventArgs)
        savedPalAspectValue = GetSelectedPalAspectName()
        UpdatePalAspectUiState()
        UpdateStaticInfo()
        SaveOperatorSettings()
        RefreshIdlePreviewForInputSettingChange("Updating PAL aspect...")
    End Sub

    Private Sub OnDeviceChanged(sender As Object, e As EventArgs)
        If suppressDeviceSelectionChanged Then
            Return
        End If

        Dim previousDeviceName = If(String.IsNullOrWhiteSpace(reservedDeviceName), NoDeckLinkSourceName, reservedDeviceName)

        If Not EnsureExclusiveDeviceSelection(saveIfSelectionChanged:=True, allowSwap:=True, keepCurrentReservationOnFailure:=True) Then
            If String.IsNullOrWhiteSpace(GetSelectedDeckLinkDeviceName()) Then
                TearDownAudioMonitor(fast:=True)
                savedDeviceName = GetSelectedDeviceName()
                SaveOperatorSettings()
                StopIdlePreview("Source set to None.", fast:=True)
                UpdateStaticInfo()
                Return
            End If

            suppressDeviceSelectionChanged = True

            Try
                deviceComboBox.SelectedItem = previousDeviceName
            Finally
                suppressDeviceSelectionChanged = False
            End Try

            UpdateStaticInfo()
            Return
        End If

        savedDeviceName = GetSelectedDeviceName()
        UpdateStaticInfo()
        SaveOperatorSettings()

        If captureRunner IsNot Nothing Then
            Return
        End If

        TearDownAudioMonitor(fast:=True)
        StopIdlePreview("Switching device...", fast:=True)
        StartIdlePreview()
    End Sub

    Private Function ResolveFfmpegPath() As String
        Return Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")
    End Function

    Private Function ResolveFfplayPath(ffmpegPath As String) As String
        If Not String.IsNullOrWhiteSpace(ffmpegPath) AndAlso (ffmpegPath.Contains(Path.DirectorySeparatorChar) OrElse ffmpegPath.Contains(Path.AltDirectorySeparatorChar)) Then
            Dim ffmpegDirectory = Path.GetDirectoryName(ffmpegPath)

            If Not String.IsNullOrWhiteSpace(ffmpegDirectory) Then
                Dim siblingPath = Path.Combine(ffmpegDirectory, "ffplay.exe")

                If File.Exists(siblingPath) Then
                    Return siblingPath
                End If
            End If
        End If

        Return Nothing
    End Function

    Private Function ResolveFfmbcPath() As String
        Dim primaryPath = Path.Combine(AppContext.BaseDirectory, "ffmbc.exe")

        If File.Exists(primaryPath) Then
            Return primaryPath
        End If

        For Each candidatePath In Directory.EnumerateFiles(AppContext.BaseDirectory, "ffmbc*.exe")
            If File.Exists(candidatePath) Then
                Return candidatePath
            End If
        Next

        Return Nothing
    End Function

    Private Function CloneOptionsWithOutputFolder(sourceOptions As RecorderOptions, outputFolder As String) As RecorderOptions
        Return New RecorderOptions With {
            .FfmpegPath = sourceOptions.FfmpegPath,
            .DeviceName = sourceOptions.DeviceName,
            .FormatCode = sourceOptions.FormatCode,
            .AudioInput = sourceOptions.AudioInput,
            .Channels = sourceOptions.Channels,
            .OutputFolder = outputFolder,
            .FilePrefix = sourceOptions.FilePrefix,
            .FileNameSuffix = sourceOptions.FileNameSuffix,
            .ClipDurationSeconds = sourceOptions.ClipDurationSeconds,
            .ContainerExtension = sourceOptions.ContainerExtension,
            .VideoFilter = sourceOptions.VideoFilter,
            .PreviewVideoFilter = sourceOptions.PreviewVideoFilter,
            .OutputOptions = sourceOptions.OutputOptions,
            .UseSonyCompatibleAudioLayout = sourceOptions.UseSonyCompatibleAudioLayout,
            .UseIntervalSegments = sourceOptions.UseIntervalSegments
        }
    End Function

    Private Function CreateFfmbcTempOutputFolder(finalOutputFolder As String) As String
        Dim tempFolder = Path.Combine(finalOutputFolder, ".ffmbc-temp", GetRecordingPrefix(), DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"))
        Directory.CreateDirectory(tempFolder)
        Return tempFolder
    End Function

    Private Sub ResetFfmbcFinalizeState()
        SyncLock ffmbcFinalizeSync
            ffmbcProcessedTempFiles.Clear()
            ffmbcProcessingTempFiles.Clear()
            ffmbcBackgroundFinalizeTask = Nothing
        End SyncLock
    End Sub

    Private Function BuildFfmbcSonyCompatibleArguments(inputFilePath As String, outputFilePath As String) As String
        Return $"-y -i {Quote(inputFilePath)} -an -target xdcamhd422 -tff -vtag xd5c {Quote(outputFilePath)} " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:1:0:0:1:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:2:0:0:2:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:3:0:0:3:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:4:0:0:4:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:5:0:0:5:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:6:0:0:6:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:7:0:0:7:0 " &
            "-acodec pcm_s24le -ar 48000 -newaudio -map_audio_channel 0:8:0:0:8:0"
    End Function

    Private Function RunFinalizeProcess(executablePath As String, arguments As String, workingDirectory As String) As String
        Dim startInfo As New ProcessStartInfo() With {
            .FileName = executablePath,
            .Arguments = arguments,
            .WorkingDirectory = workingDirectory,
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True
        }

        Using process As New Process() With {.StartInfo = startInfo}
            If Not process.Start() Then
                Return "FFmbc could not be started."
            End If

            Dim standardOutput As New StringBuilder()
            Dim standardError As New StringBuilder()

            AddHandler process.OutputDataReceived,
                Sub(sender, e)
                    If e.Data IsNot Nothing Then
                        standardOutput.AppendLine(e.Data)
                    End If
                End Sub

            AddHandler process.ErrorDataReceived,
                Sub(sender, e)
                    If e.Data IsNot Nothing Then
                        standardError.AppendLine(e.Data)
                    End If
                End Sub

            process.BeginOutputReadLine()
            process.BeginErrorReadLine()
            process.WaitForExit()

            If standardOutput.Length > 0 Then
                For Each line In standardOutput.ToString().Split({ControlChars.CrLf, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)
                    AppendLog($"FFmbc: {line}")
                Next
            End If

            If standardError.Length > 0 Then
                For Each line In standardError.ToString().Split({ControlChars.CrLf, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)
                    AppendLog($"FFmbc: {line}")
                Next
            End If

            If process.ExitCode <> 0 Then
                Return $"FFmbc exited with code {process.ExitCode}."
            End If
        End Using

        Return Nothing
    End Function

    Private Function FinalizeFfmbcFiles(tempFilePaths As IEnumerable(Of String), finalOutputFolder As String, Optional isBackgroundBatch As Boolean = False) As String
        Dim ffmbcPath = ResolveFfmbcPath()

        If String.IsNullOrWhiteSpace(ffmbcPath) OrElse Not File.Exists(ffmbcPath) Then
            Return $"ffmbc.exe was not found in {AppContext.BaseDirectory}."
        End If

        Directory.CreateDirectory(finalOutputFolder)
        Dim finalizedFiles As New List(Of String)()
        Dim claimedFiles = tempFilePaths.ToList()

        Try
            For Each tempFilePath In claimedFiles
                UpdateFinalizeStatus(Path.GetDirectoryName(tempFilePath))
                Dim finalFilePath = Path.Combine(finalOutputFolder, Path.GetFileName(tempFilePath))
                Dim prefix = If(isBackgroundBatch, "Background finalizing", "Finalizing")
                AppendLog($"{prefix} {Path.GetFileName(tempFilePath)} with FFmbc...")

                Dim finalizeError = RunFinalizeProcess(ffmbcPath, BuildFfmbcSonyCompatibleArguments(tempFilePath, finalFilePath), finalOutputFolder)

                If Not String.IsNullOrWhiteSpace(finalizeError) Then
                    If isBackgroundBatch Then
                        AppendLog($"Sony-compatible background finalization failed for {Path.GetFileName(tempFilePath)}: {finalizeError}")
                    End If

                    Return finalizeError
                End If

                finalizedFiles.Add(tempFilePath)

                Try
                    File.Delete(tempFilePath)
                Catch ex As Exception
                    AppendLog($"FFmbc finalize succeeded, but the temp file could not be deleted: {ex.Message}")
                End Try

                UpdateFinalizeStatus(Path.GetDirectoryName(tempFilePath))
            Next
        Finally
            SyncLock ffmbcFinalizeSync
                For Each claimedFile In claimedFiles
                    ffmbcProcessingTempFiles.Remove(claimedFile)
                Next

                For Each finalizedFile In finalizedFiles
                    ffmbcProcessedTempFiles.Add(finalizedFile)
                Next
            End SyncLock
        End Try

        Return Nothing
    End Function

    Private Function GetFfmbcCandidateFiles(tempOutputFolder As String, includeNewestFile As Boolean) As List(Of String)
        Dim candidateFiles As New List(Of String)()

        If String.IsNullOrWhiteSpace(tempOutputFolder) OrElse Not Directory.Exists(tempOutputFolder) Then
            Return candidateFiles
        End If

        For Each tempFilePath In Directory.GetFiles(tempOutputFolder, "*.mxf", SearchOption.TopDirectoryOnly)
            Try
                Dim fileInfo As New FileInfo(tempFilePath)

                If fileInfo.Length > 0 Then
                    candidateFiles.Add(tempFilePath)
                End If
            Catch
            End Try
        Next

        candidateFiles.Sort(Function(leftPath, rightPath)
                                Dim leftTime = File.GetLastWriteTimeUtc(leftPath)
                                Dim rightTime = File.GetLastWriteTimeUtc(rightPath)
                                Dim comparison = DateTime.Compare(leftTime, rightTime)

                                If comparison <> 0 Then
                                    Return comparison
                                End If

                                Return StringComparer.OrdinalIgnoreCase.Compare(leftPath, rightPath)
                            End Function)

        If Not includeNewestFile AndAlso candidateFiles.Count > 0 Then
            candidateFiles.RemoveAt(candidateFiles.Count - 1)
        End If

        Dim availableFiles As New List(Of String)()

        SyncLock ffmbcFinalizeSync
            For Each candidateFile In candidateFiles
                If Not ffmbcProcessedTempFiles.Contains(candidateFile) AndAlso Not ffmbcProcessingTempFiles.Contains(candidateFile) Then
                    availableFiles.Add(candidateFile)
                End If
            Next
        End SyncLock

        Return availableFiles
    End Function

    Private Function HasAnyFfmbcTempFiles(tempOutputFolder As String) As Boolean
        If String.IsNullOrWhiteSpace(tempOutputFolder) OrElse Not Directory.Exists(tempOutputFolder) Then
            Return False
        End If

        Return Directory.EnumerateFiles(tempOutputFolder, "*.mxf", SearchOption.TopDirectoryOnly).Any()
    End Function

    Private Function GetExistingFfmbcTempFileCount(tempOutputFolder As String) As Integer
        If String.IsNullOrWhiteSpace(tempOutputFolder) OrElse Not Directory.Exists(tempOutputFolder) Then
            Return 0
        End If

        Return Directory.EnumerateFiles(tempOutputFolder, "*.mxf", SearchOption.TopDirectoryOnly).Count()
    End Function

    Private Function GetPendingFfmbcFinalizeSessionsSnapshot() As List(Of PendingFfmbcFinalizeSession)
        SyncLock ffmbcFinalizeSync
            Return pendingFfmbcFinalizeSessions.ToList()
        End SyncLock
    End Function

    Private Sub AddPendingFfmbcFinalizeSession(tempOutputFolder As String, finalOutputFolder As String)
        If String.IsNullOrWhiteSpace(tempOutputFolder) OrElse String.IsNullOrWhiteSpace(finalOutputFolder) Then
            Return
        End If

        SyncLock ffmbcFinalizeSync
            If pendingFfmbcFinalizeSessions.Any(Function(session) String.Equals(session.TempOutputFolder, tempOutputFolder, StringComparison.OrdinalIgnoreCase)) Then
                Return
            End If

            pendingFfmbcFinalizeSessions.Add(New PendingFfmbcFinalizeSession(tempOutputFolder, finalOutputFolder))
        End SyncLock
    End Sub

    Private Function GetProcessingFfmbcTempFileCount(tempOutputFolder As String) As Integer
        If String.IsNullOrWhiteSpace(tempOutputFolder) Then
            Return 0
        End If

        SyncLock ffmbcFinalizeSync
            Return ffmbcProcessingTempFiles.Where(Function(filePath) String.Equals(Path.GetDirectoryName(filePath), tempOutputFolder, StringComparison.OrdinalIgnoreCase)).Count()
        End SyncLock
    End Function

    Private Function GetPendingFinalizeClipCount() As Integer
        Dim totalCount = 0

        For Each pendingSession In GetPendingFfmbcFinalizeSessionsSnapshot()
            Dim knownFiles As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            If Directory.Exists(pendingSession.TempOutputFolder) Then
                For Each filePath In Directory.EnumerateFiles(pendingSession.TempOutputFolder, "*.mxf", SearchOption.TopDirectoryOnly)
                    knownFiles.Add(filePath)
                Next
            End If

            SyncLock ffmbcFinalizeSync
                For Each processingFilePath In ffmbcProcessingTempFiles
                    If String.Equals(Path.GetDirectoryName(processingFilePath), pendingSession.TempOutputFolder, StringComparison.OrdinalIgnoreCase) Then
                        knownFiles.Add(processingFilePath)
                    End If
                Next
            End SyncLock

            totalCount += knownFiles.Count
        Next

        Return totalCount
    End Function

    Private Function HasPendingFfmbcFinalizeWork() As Boolean
        If captureRunner IsNot Nothing AndAlso currentRecordingUsesFfmbcFinalize AndAlso Not String.IsNullOrWhiteSpace(currentRecordingTempOutputFolder) Then
            Return True
        End If

        If GetPendingFfmbcFinalizeSessionsSnapshot().Count > 0 Then
            Return True
        End If

        SyncLock ffmbcFinalizeSync
            Return ffmbcProcessingTempFiles.Count > 0
        End SyncLock
    End Function

    Private Sub CleanupCompletedFfmbcFinalizeSessions()
        SyncLock ffmbcFinalizeSync
            For index = pendingFfmbcFinalizeSessions.Count - 1 To 0 Step -1
                Dim pendingSession = pendingFfmbcFinalizeSessions(index)
                Dim hasFiles = Directory.Exists(pendingSession.TempOutputFolder) AndAlso Directory.EnumerateFiles(pendingSession.TempOutputFolder, "*.mxf", SearchOption.TopDirectoryOnly).Any()
                Dim hasProcessingFiles = ffmbcProcessingTempFiles.Any(Function(filePath) String.Equals(Path.GetDirectoryName(filePath), pendingSession.TempOutputFolder, StringComparison.OrdinalIgnoreCase))

                If hasFiles OrElse hasProcessingFiles Then
                    Continue For
                End If

                pendingFfmbcFinalizeSessions.RemoveAt(index)

                Try
                    If Directory.Exists(pendingSession.TempOutputFolder) AndAlso Directory.GetFileSystemEntries(pendingSession.TempOutputFolder).Length = 0 Then
                        Directory.Delete(pendingSession.TempOutputFolder, recursive:=False)
                    End If
                Catch
                End Try
            Next
        End SyncLock
    End Sub

    Private Sub UpdateFinalizeStatus(tempOutputFolder As String)
        If InvokeRequired Then
            BeginInvoke(New Action(Of String)(AddressOf UpdateFinalizeStatus), tempOutputFolder)
            Return
        End If

        CleanupCompletedFfmbcFinalizeSessions()

        Dim wasFinalizing = isFinalizingRecordingValue
        Dim remainingClipCount = GetPendingFinalizeClipCount()
        isFinalizingRecordingValue = remainingClipCount > 0

        If captureRunner IsNot Nothing Then
            UpdateRecorderStatusAccent()
            Return
        End If

        If remainingClipCount > 0 Then
            statusValueLabel.Text = $"Finalizing {remainingClipCount} clip{If(remainingClipCount = 1, "", "s")}..."
            statusValueLabel.ForeColor = Color.DarkOrange
        Else
            statusValueLabel.Text = "Ready"
            statusValueLabel.ForeColor = Color.DarkGreen
            If wasFinalizing Then
                AppendLog("Ready. Finalization queue is empty.")
            End If
        End If

        UpdateRecorderStatusAccent()
        UpdateUiState(False)
    End Sub

    Private Function ClaimFfmbcCandidateFiles(tempOutputFolder As String, includeNewestFile As Boolean) As List(Of String)
        Dim candidateFiles = GetFfmbcCandidateFiles(tempOutputFolder, includeNewestFile)

        If candidateFiles.Count = 0 Then
            Return candidateFiles
        End If

        SyncLock ffmbcFinalizeSync
            For Each candidateFile In candidateFiles
                ffmbcProcessingTempFiles.Add(candidateFile)
            Next
        End SyncLock

        Return candidateFiles
    End Function

    Private Sub StartBackgroundFfmbcFinalization()
        Dim finalizeSessions = GetPendingFfmbcFinalizeSessionsSnapshot()

        If currentRecordingUsesFfmbcFinalize AndAlso captureRunner IsNot Nothing AndAlso
            Not String.IsNullOrWhiteSpace(currentRecordingTempOutputFolder) AndAlso
            Not String.IsNullOrWhiteSpace(currentRecordingFinalOutputFolder) Then
            finalizeSessions.Add(New PendingFfmbcFinalizeSession(currentRecordingTempOutputFolder, currentRecordingFinalOutputFolder))
        End If

        For Each finalizeSession In finalizeSessions
            Dim isCurrentRecordingSession = captureRunner IsNot Nothing AndAlso
                currentRecordingUsesFfmbcFinalize AndAlso
                String.Equals(finalizeSession.TempOutputFolder, currentRecordingTempOutputFolder, StringComparison.OrdinalIgnoreCase)

            Dim candidateFiles = ClaimFfmbcCandidateFiles(finalizeSession.TempOutputFolder, includeNewestFile:=Not isCurrentRecordingSession)
            QueueFfmbcFiles(candidateFiles, finalizeSession.FinalOutputFolder, isBackgroundBatch:=True)
        Next
    End Sub

    Private Sub QueueFfmbcFiles(tempFilePaths As IEnumerable(Of String), finalOutputFolder As String, Optional isBackgroundBatch As Boolean = False)
        If tempFilePaths Is Nothing Then
            Return
        End If

        For Each tempFilePath In tempFilePaths
            Dim queuedFilePath = tempFilePath
            Dim queuedOutputFolder = finalOutputFolder
            Dim queuedIsBackgroundBatch = isBackgroundBatch

            FfmbcConversionQueue.Enqueue(
                Sub()
                    ProcessQueuedFfmbcFile(queuedFilePath, queuedOutputFolder, queuedIsBackgroundBatch)
                End Sub)
        Next
    End Sub

    Private Sub ProcessQueuedFfmbcFile(tempFilePath As String, finalOutputFolder As String, isBackgroundBatch As Boolean)
        Dim tempOutputFolder = Path.GetDirectoryName(tempFilePath)
        Dim finalFilePath = Path.Combine(finalOutputFolder, Path.GetFileName(tempFilePath))
        Dim prefix = If(isBackgroundBatch, "Background finalizing", "Finalizing")
        Dim finalizeError As String = Nothing

        Try
            Dim ffmbcPath = ResolveFfmbcPath()

            If String.IsNullOrWhiteSpace(ffmbcPath) OrElse Not File.Exists(ffmbcPath) Then
                finalizeError = $"ffmbc.exe was not found in {AppContext.BaseDirectory}."
                Return
            End If

            Directory.CreateDirectory(finalOutputFolder)
            UpdateFinalizeStatus(tempOutputFolder)
            AppendLog($"{prefix} {Path.GetFileName(tempFilePath)} with FFmbc...")
            finalizeError = RunFinalizeProcess(ffmbcPath, BuildFfmbcSonyCompatibleArguments(tempFilePath, finalFilePath), finalOutputFolder)

            If String.IsNullOrWhiteSpace(finalizeError) Then
                Try
                    File.Delete(tempFilePath)
                Catch ex As Exception
                    AppendLog($"FFmbc finalize succeeded, but the temp file could not be deleted: {ex.Message}")
                End Try
            End If
        Finally
            SyncLock ffmbcFinalizeSync
                ffmbcProcessingTempFiles.Remove(tempFilePath)

                If String.IsNullOrWhiteSpace(finalizeError) Then
                    ffmbcProcessedTempFiles.Add(tempFilePath)
                End If
            End SyncLock

            If Not String.IsNullOrWhiteSpace(finalizeError) Then
                AppendLog($"Sony-compatible MXF finalization failed: {finalizeError}")
            End If

            CleanupCompletedFfmbcFinalizeSessions()
            UpdateFinalizeStatus(tempOutputFolder)
        End Try
    End Sub

    Private Async Function AwaitBackgroundFfmbcFinalizationAsync() As Task(Of String)
        Dim backgroundTask As Task(Of String) = Nothing

        SyncLock ffmbcFinalizeSync
            backgroundTask = ffmbcBackgroundFinalizeTask
        End SyncLock

        If backgroundTask Is Nothing Then
            Return Nothing
        End If

        Dim finalizeError = Await backgroundTask

        SyncLock ffmbcFinalizeSync
            If Object.ReferenceEquals(ffmbcBackgroundFinalizeTask, backgroundTask) Then
                ffmbcBackgroundFinalizeTask = Nothing
            End If
        End SyncLock

        Return finalizeError
    End Function

    Private Async Function FinalizeAllPendingFfmbcFilesAsync(tempOutputFolder As String, finalOutputFolder As String) As Task(Of String)
        Dim emptyPassCount = 0

        Do
            Dim backgroundError = Await AwaitBackgroundFfmbcFinalizationAsync()

            If Not String.IsNullOrWhiteSpace(backgroundError) Then
                Return backgroundError
            End If

            Dim finalizeError = Await Task.Run(Function() FinalizeRemainingRecordingWithFfmbc(tempOutputFolder, finalOutputFolder))

            If Not String.IsNullOrWhiteSpace(finalizeError) Then
                Return finalizeError
            End If

            Dim hasPendingFiles = GetFfmbcCandidateFiles(tempOutputFolder, includeNewestFile:=True).Count > 0
            Dim hasActiveBackgroundTask As Boolean

            SyncLock ffmbcFinalizeSync
                hasActiveBackgroundTask = ffmbcBackgroundFinalizeTask IsNot Nothing AndAlso Not ffmbcBackgroundFinalizeTask.IsCompleted
            End SyncLock

            If hasPendingFiles OrElse hasActiveBackgroundTask Then
                emptyPassCount = 0
                Continue Do
            End If

            emptyPassCount += 1

            If emptyPassCount >= 2 Then
                Return Nothing
            End If

            Await Task.Delay(250)
        Loop
    End Function

    Private Function FinalizeRemainingRecordingWithFfmbc(tempOutputFolder As String, finalOutputFolder As String) As String
        If String.IsNullOrWhiteSpace(tempOutputFolder) OrElse Not Directory.Exists(tempOutputFolder) Then
            Return Nothing
        End If

        Dim remainingFiles = ClaimFfmbcCandidateFiles(tempOutputFolder, includeNewestFile:=True)

        If remainingFiles.Count = 0 Then
            Return Nothing
        End If

        Dim finalizeError = FinalizeFfmbcFiles(remainingFiles, finalOutputFolder)

        Try
            If Directory.Exists(tempOutputFolder) AndAlso Directory.GetFileSystemEntries(tempOutputFolder).Length = 0 Then
                Directory.Delete(tempOutputFolder, recursive:=False)
            End If
        Catch
        End Try

        Return finalizeError
    End Function

    Private Sub StartFfmbcFinalizeTimer()
        If Not ffmbcFinalizeTimer.Enabled Then
            ffmbcFinalizeTimer.Start()
        End If
    End Sub

    Private Sub StopFfmbcFinalizeTimer()
        ffmbcFinalizeTimer.Stop()
    End Sub

    Private Sub OnFfmbcFinalizeTimerTick(sender As Object, e As EventArgs)
        CleanupCompletedFfmbcFinalizeSessions()

        If Not HasPendingFfmbcFinalizeWork() Then
            StopFfmbcFinalizeTimer()
            Return
        End If

        StartBackgroundFfmbcFinalization()
    End Sub

    Private Sub StartIdlePreview()
        If hasDisposedResources OrElse IsDisposed Then
            Return
        End If

        If captureRunner IsNot Nothing OrElse previewRunner IsNot Nothing OrElse recordingPreviewReader IsNot Nothing Then
            Return
        End If

        Dim options = CreateDefaultOptions()
        Dim hasAudioMonitor = speakerMonitorEnabledValue AndAlso Not String.IsNullOrWhiteSpace(ResolveFfplayPath(options.FfmpegPath))

        If hasAudioMonitor AndAlso audioMonitorPort <= 0 Then
            audioMonitorPort = GetAvailableTcpPort()
        End If

        previewStateLabel.Text = "Starting preview..."
        previewStateLabel.ForeColor = Color.DarkOrange

        Try
            previewRunner = New PreviewFrameReader()
            previewRunner.Start(options.FfmpegPath, options.BuildPreviewWithAudioMonitorArguments(If(hasAudioMonitor, audioMonitorPort, 0), PreviewWidth, PreviewFrameRate), AppContext.BaseDirectory)

            If hasAudioMonitor Then
                If Not EnsureAudioMonitor(options) Then
                    ScheduleAudioMonitorRetry()
                End If
            End If

            AppendLog("Idle preview started.")
        Catch ex As Exception
            previewRunner = Nothing
            previewStateLabel.Text = "Preview unavailable"
            previewStateLabel.ForeColor = Color.DarkOrange
            AppendLog($"Preview failed: {GetFriendlyProcessError(ex)}")
        End Try
    End Sub

    Private Sub StopIdlePreview(statusText As String, Optional fast As Boolean = False)
        If previewRunner Is Nothing Then
            previewStateLabel.Text = statusText
            previewStateLabel.ForeColor = Color.DarkOrange
            Return
        End If

        Dim runner = previewRunner
        previewRunner = Nothing

        If fast Then
            runner.Dispose()
        Else
            runner.Stop()
            runner.Dispose()
        End If

        previewStateLabel.Text = statusText
        previewStateLabel.ForeColor = Color.DarkOrange
    End Sub

    Private Function GetAvailableTcpPort() As Integer
        Using listener As New TcpListener(IPAddress.Loopback, 0)
            listener.Start()
            Return DirectCast(listener.LocalEndpoint, IPEndPoint).Port
        End Using
    End Function

    Private Function GetAvailableUdpPort() As Integer
        Using udpClient As New UdpClient(New IPEndPoint(IPAddress.Loopback, 0))
            Return DirectCast(udpClient.Client.LocalEndPoint, IPEndPoint).Port
        End Using
    End Function

    Private Function EnsureAudioMonitor(options As RecorderOptions, Optional logFailure As Boolean = True) As Boolean
        Dim ffplayPath = ResolveFfplayPath(options.FfmpegPath)

        If String.IsNullOrWhiteSpace(ffplayPath) Then
            If logFailure Then
                AppendLog($"ffplay.exe was not found in {AppContext.BaseDirectory}. Live speaker monitoring is unavailable.")
            End If
            Return False
        End If

        If audioMonitorPort <= 0 Then
            audioMonitorPort = GetAvailableTcpPort()
        End If

        If audioMonitorRunner IsNot Nothing Then
            Return True
        End If

        Try
            audioMonitorRunner = New FfmpegProcessRunner()
            audioMonitorRunner.Start(ffplayPath, BuildAudioMonitorArguments(audioMonitorPort, 2), AppContext.BaseDirectory)
            StopAudioMonitorRetry()
            AppendLog("Audio monitor started.")
            Return True
        Catch ex As Exception
            audioMonitorRunner = Nothing
            If logFailure Then
                AppendLog($"Audio monitor failed: {GetFriendlyProcessError(ex)}")
            End If
            Return False
        End Try
    End Function

    Private Function BuildAudioMonitorArguments(audioMonitorPort As Integer, channels As Integer) As String
        Return $"-hide_banner -loglevel warning -nostats -nodisp -sync audio -volume 100 -i {Quote($"tcp://127.0.0.1:{audioMonitorPort}")}"
    End Function

    Private Function GetAudioChannelLayout(channels As Integer) As String
        If channels <= 1 Then
            Return "mono"
        End If

        Return "stereo"
    End Function

    Private Shared Function Quote(value As String) As String
        Dim safeValue = If(value, String.Empty).Replace("""", String.Empty)
        Return $"""{safeValue}"""
    End Function

    Private Sub StartRecording(sender As Object, e As EventArgs)
        If Not deckLinkInputAvailableValue Then
            AppendLog($"Recording is disabled for {GetRecordingPrefix()}: {deckLinkUnavailableReason}.")
            Return
        End If

        If captureRunner IsNot Nothing Then
            Return
        End If

        Dim options = CreateDefaultOptions()
        Dim selectedProfile = GetSelectedRecordingProfile()
        Dim recordingOptions = options
        Dim previewPort = GetAvailableTcpPort()
        Dim hasAudioMonitor = speakerMonitorEnabledValue AndAlso Not String.IsNullOrWhiteSpace(ResolveFfplayPath(options.FfmpegPath))

        If selectedProfile.UseFfmbcFinalize Then
            Dim ffmbcPath = ResolveFfmbcPath()

            If String.IsNullOrWhiteSpace(ffmbcPath) OrElse Not File.Exists(ffmbcPath) Then
                Dim missingFfmbcMessage = $"ffmbc.exe was not found in {AppContext.BaseDirectory}. Copy the local FFmbc build there before using XDCAM Sony Compatible."
                AppendLog(missingFfmbcMessage)
                MessageBox.Show(Me, missingFfmbcMessage, "Unable To Start Recording", MessageBoxButtons.OK, MessageBoxIcon.Error)
                Return
            End If

            currentRecordingUsesFfmbcFinalize = True
            currentRecordingFinalOutputFolder = options.OutputFolder
            currentRecordingTempOutputFolder = CreateFfmbcTempOutputFolder(options.OutputFolder)
            recordingOptions = CloneOptionsWithOutputFolder(options, currentRecordingTempOutputFolder)
        Else
            currentRecordingUsesFfmbcFinalize = False
            currentRecordingTempOutputFolder = Nothing
            currentRecordingFinalOutputFolder = Nothing
        End If

        If hasAudioMonitor Then
            TearDownAudioMonitor(fast:=True)

            If audioMonitorPort <= 0 Then
                audioMonitorPort = GetAvailableTcpPort()
            End If
        End If

        Directory.CreateDirectory(recordingOptions.OutputFolder)
        StopIdlePreview("Switching to recording preview...", fast:=True)

        Dim outputPathOrPattern = If(recordingOptions.UseIntervalSegments, recordingOptions.BuildOutputPattern(), recordingOptions.BuildUniqueOutputPath())
        Dim arguments = recordingOptions.BuildRecordingWithPreviewArguments(outputPathOrPattern, previewPort, If(hasAudioMonitor, audioMonitorPort, 0), PreviewWidth, PreviewFrameRate)

        logTextBox.Clear()
        If recordingOptions.UseIntervalSegments Then
            AppendLog($"Clip pattern: {outputPathOrPattern}")
        Else
            AppendLog($"Output file: {outputPathOrPattern}")
        End If

        If currentRecordingUsesFfmbcFinalize Then
            If recordingOptions.UseIntervalSegments Then
                AppendLog("XDCAM Sony Compatible will finalize completed temp clips with FFmbc in the background while recording.")
            Else
                AppendLog("XDCAM Sony Compatible will finalize the temp file with FFmbc after recording stops.")
            End If
        End If

        Try
            RecordingCatalogService.Instance.RegisterSession(New RecordingSessionMetadata With {
                .OutputFolder = options.OutputFolder,
                .SourceName = GetRecordingPrefix(),
                .DeviceOrUrl = If(options.DeviceName, String.Empty),
                .ProfileName = selectedProfile.DisplayName,
                .RecordingMode = GetSelectedRecordingModeName(),
                .InputMode = GetSelectedInputModeName()
            })

            captureRunner = New FfmpegProcessRunner()
            captureRunner.Start(recordingOptions.FfmpegPath, arguments, recordingOptions.OutputFolder)

            If hasAudioMonitor Then
                If Not EnsureAudioMonitor(options) Then
                    ScheduleAudioMonitorRetry()
                End If
            End If

            Dim previewConnected = TryStartRecordingPreview(previewPort, 250)

            If Not previewConnected Then
                ScheduleRecordingPreviewRetry(previewPort)
            End If

            UpdateUiState(True)
            recordingStartedAtUtc = DateTime.UtcNow
            UpdateRecordingElapsedDisplay()
            statusValueLabel.Text = "Recording"
            statusValueLabel.ForeColor = Color.Firebrick
            UpdateRecorderStatusAccent()
            previewStateLabel.Text = If(previewConnected, If(audioMonitorRunner IsNot Nothing, "Live preview and speaker monitoring active while recording.", "Live preview active while recording."), "Recording started. Preview is reconnecting...")
            previewStateLabel.ForeColor = Color.DarkGreen

            If currentRecordingUsesFfmbcFinalize Then
                StartFfmbcFinalizeTimer()
            End If
        Catch ex As Exception
            AppendLog($"Failed to start recording: {GetFriendlyProcessError(ex)}")
            TearDownRecordingSession()
            currentRecordingUsesFfmbcFinalize = False
            currentRecordingTempOutputFolder = Nothing
            currentRecordingFinalOutputFolder = Nothing
            StopFfmbcFinalizeTimer()
            UpdateUiState(False)
            statusValueLabel.Text = "Idle"
            statusValueLabel.ForeColor = Color.DarkGreen
            recordingStartedAtUtc = Nothing
            UpdateRecordingElapsedDisplay()
            UpdateRecorderStatusAccent()
            MessageBox.Show(Me, GetFriendlyProcessError(ex), "Unable To Start Recording", MessageBoxButtons.OK, MessageBoxIcon.Error)
            StartIdlePreview()
        End Try
    End Sub

    Private Async Sub StopRecording(sender As Object, e As EventArgs)
        If captureRunner Is Nothing OrElse isStoppingCaptureValue Then
            Return
        End If

        Dim runner = captureRunner
        isStoppingCaptureValue = True
        stopButton.Enabled = False
        statusValueLabel.Text = "Stopping"
        statusValueLabel.ForeColor = Color.DarkOrange
        UpdateRecorderStatusAccent()
        AppendLog("Stopping recording...")
        UpdateUiState(True)

        Try
            Await Task.Run(Sub() runner.Stop())
        Catch ex As Exception
            AppendLog($"Stop request failed: {ex.Message}")
        Finally
            isStoppingCaptureValue = False
            UpdateUiState(captureRunner IsNot Nothing)
            UpdateRecorderStatusAccent()
        End Try
    End Sub

    Private Sub UpdateUiState(isRecording As Boolean)
        Dim isBusy = isRecording
        recordButton.Enabled = deckLinkInputAvailableValue AndAlso Not isBusy
        stopButton.Enabled = isRecording AndAlso Not isStoppingCaptureValue
        recordingModeComboBox.Enabled = Not isBusy
        UpdateRecordingModeUiState()
        intervalUpDown.Enabled = Not isBusy AndAlso intervalUpDown.Visible
        profileComboBox.Enabled = Not isBusy
        inputModeComboBox.Enabled = Not isBusy
        deviceComboBox.Enabled = Not isBusy
        includeInRecordAllCheckBox.Enabled = Not isBusy
        UpdatePalAspectUiState()
    End Sub

    Private Sub SetDeckLinkAvailability(isAvailable As Boolean, Optional unavailableReason As String = "No free DeckLink input available")
        deckLinkInputAvailableValue = isAvailable
        deckLinkUnavailableReason = unavailableReason

        If isAvailable Then
            statusValueLabel.Text = "Idle"
            statusValueLabel.ForeColor = Color.DarkGreen
            previewStateLabel.Text = "Preview starting..."
        Else
            statusValueLabel.Text = "No Input"
            statusValueLabel.ForeColor = Color.DarkOrange
            previewStateLabel.Text = deckLinkUnavailableReason
            previewStateLabel.ForeColor = Color.DarkOrange
            previewStateLabel.Visible = True
            recordingStartedAtUtc = Nothing
            UpdateRecordingElapsedDisplay()
        End If

        UpdateUiState(captureRunner IsNot Nothing)
        UpdatePalAspectUiState()
        UpdateRecorderStatusAccent()
    End Sub

    Private Sub AppendLog(message As String)
        If InvokeRequired Then
            BeginInvoke(New Action(Of String)(AddressOf AppendLog), message)
            Return
        End If

        logTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}")
    End Sub

    Private Sub OnCpuUsageTimerTick(sender As Object, e As EventArgs)
        UpdateCpuUsageDisplay()
    End Sub

    Private Sub UpdateCpuUsageDisplay()
        Dim activeProcessIds = GetActiveProcessIds()
        Dim activeSamples As New Dictionary(Of Integer, CpuSample)()
        Dim totalCpuPercent = 0.0

        For Each processId In activeProcessIds
            Try
                Using runningProcess As Process = Process.GetProcessById(processId)
                    If runningProcess.HasExited Then
                        Continue For
                    End If

                    Dim currentSample As New CpuSample With {
                        .TimestampUtc = DateTime.UtcNow,
                        .ProcessorTime = runningProcess.TotalProcessorTime
                    }

                    activeSamples(processId) = currentSample

                    Dim previousSample As CpuSample = Nothing

                    If lastCpuSamples.TryGetValue(processId, previousSample) Then
                        Dim elapsedWallClock = (currentSample.TimestampUtc - previousSample.TimestampUtc).TotalMilliseconds
                        Dim elapsedCpu = (currentSample.ProcessorTime - previousSample.ProcessorTime).TotalMilliseconds

                        If elapsedWallClock > 0 Then
                            totalCpuPercent += Math.Max(0.0, (elapsedCpu / (elapsedWallClock * Environment.ProcessorCount)) * 100.0)
                        End If
                    End If
                End Using
            Catch
            End Try
        Next

        lastCpuSamples = activeSamples
        currentCpuUsagePercentValue = totalCpuPercent
        RaiseEvent CpuUsageChanged(Me, New CpuUsageChangedEventArgs(currentCpuUsagePercentValue))
        UpdateRecordingElapsedDisplay()
    End Sub

    Private Sub UpdateRecordingElapsedDisplay()
        If Not recordingStartedAtUtc.HasValue Then
            recordingElapsedLabel.Visible = False
            Return
        End If

        Dim elapsed = DateTime.UtcNow - recordingStartedAtUtc.Value
        recordingElapsedLabel.Text = $"REC {CInt(Math.Floor(elapsed.TotalHours)):00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
        recordingElapsedLabel.Visible = True
    End Sub

    Private Sub UpdateRecorderStatusAccent()
        If captureRunner IsNot Nothing Then
            recorderStatusStrip.BackColor = Color.FromArgb(220, 53, 69)
        ElseIf Not deckLinkInputAvailableValue Then
            recorderStatusStrip.BackColor = Color.FromArgb(245, 159, 0)
        ElseIf String.Equals(statusValueLabel.Text, "Idle", StringComparison.OrdinalIgnoreCase) OrElse
            String.Equals(statusValueLabel.Text, "Ready", StringComparison.OrdinalIgnoreCase) Then
            recorderStatusStrip.BackColor = Color.FromArgb(47, 158, 68)
        Else
            recorderStatusStrip.BackColor = Color.FromArgb(245, 159, 0)
        End If
    End Sub

    Private Function GetActiveProcessIds() As IEnumerable(Of Integer)
        Dim processIds As New HashSet(Of Integer)()

        AddActiveProcessId(processIds, captureRunner?.GetProcessId())
        AddActiveProcessId(processIds, previewRunner?.GetProcessId())
        AddActiveProcessId(processIds, audioMonitorRunner?.GetProcessId())

        Return processIds
    End Function

    Private Sub AddActiveProcessId(processIds As ISet(Of Integer), processId As Integer?)
        If processId.HasValue AndAlso processId.Value > 0 Then
            processIds.Add(processId.Value)
        End If
    End Sub

    Private Function GetFriendlyProcessError(ex As Exception) As String
        If TypeOf ex Is Win32Exception AndAlso ex.Message.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase) Then
            Return $"ffmpeg.exe or ffplay.exe was not found in {AppContext.BaseDirectory}. Copy the local binaries there."
        End If

        Return ex.Message
    End Function

    Private Sub TearDownRecordingPreview()
        If recordingPreviewReader Is Nothing Then
            Return
        End If

        Dim reader = recordingPreviewReader
        recordingPreviewReader = Nothing
        reader.Stop()
        reader.Dispose()
    End Sub

    Private Function TryStartRecordingPreview(port As Integer, Optional connectTimeoutMs As Integer = 250) As Boolean
        If recordingPreviewReader IsNot Nothing Then
            Return True
        End If

        Try
            recordingPreviewReader = New NetworkPreviewReader()
            recordingPreviewReader.Start("127.0.0.1", port, connectTimeoutMs)
            recordingPreviewPort = 0
            recordingPreviewRetryTimer.Stop()
            Return True
        Catch ex As Exception
            If recordingPreviewReader IsNot Nothing Then
                recordingPreviewReader.Dispose()
                recordingPreviewReader = Nothing
            End If

            AppendLog($"Recording preview connection delayed: {ex.Message}")
            Return False
        End Try
    End Function

    Private Sub ScheduleRecordingPreviewRetry(port As Integer)
        recordingPreviewPort = port

        If Not recordingPreviewRetryTimer.Enabled Then
            recordingPreviewRetryTimer.Start()
        End If
    End Sub

    Private Sub StopRecordingPreviewRetry()
        recordingPreviewPort = 0
        recordingPreviewRetryTimer.Stop()
    End Sub

    Private Sub OnRecordingPreviewRetryTick(sender As Object, e As EventArgs)
        If captureRunner Is Nothing Then
            StopRecordingPreviewRetry()
            Return
        End If

        If recordingPreviewReader IsNot Nothing OrElse recordingPreviewPort <= 0 Then
            StopRecordingPreviewRetry()
            Return
        End If

        If TryStartRecordingPreview(recordingPreviewPort, 250) Then
            AppendLog("Recording preview connected after retry.")
            previewStateLabel.Text = If(audioMonitorRunner IsNot Nothing, "Live preview and speaker monitoring active while recording.", "Live preview active while recording.")
            previewStateLabel.ForeColor = Color.DarkGreen
        End If
    End Sub

    Private Function ShouldRetryAudioMonitor() As Boolean
        Return speakerMonitorEnabledValue AndAlso audioMonitorPort > 0 AndAlso (previewRunner IsNot Nothing OrElse captureRunner IsNot Nothing)
    End Function

    Private Sub ScheduleAudioMonitorRetry()
        If hasDisposedResources OrElse IsDisposed Then
            StopAudioMonitorRetry()
            Return
        End If

        If Not ShouldRetryAudioMonitor() Then
            StopAudioMonitorRetry()
            Return
        End If

        If Not audioMonitorRetryTimer.Enabled Then
            audioMonitorRetryTimer.Start()
        End If
    End Sub

    Private Sub StopAudioMonitorRetry()
        audioMonitorRetryTimer.Stop()
    End Sub

    Private Sub OnAudioMonitorRetryTick(sender As Object, e As EventArgs)
        If audioMonitorRunner IsNot Nothing Then
            StopAudioMonitorRetry()
            Return
        End If

        If Not ShouldRetryAudioMonitor() Then
            StopAudioMonitorRetry()
            Return
        End If

        If EnsureAudioMonitor(CreateDefaultOptions(), logFailure:=False) Then
            AppendLog("Audio monitor reconnected.")
            previewStateLabel.Text = GetActivePreviewStateText()
            previewStateLabel.ForeColor = Color.DarkGreen
        End If
    End Sub

    Private Sub TearDownAudioMonitor(Optional fast As Boolean = False)
        StopAudioMonitorRetry()

        If audioMonitorRunner Is Nothing Then
            Return
        End If

        Dim runner = audioMonitorRunner
        audioMonitorRunner = Nothing

        If fast Then
            runner.Dispose()
        Else
            runner.Stop()
            runner.Dispose()
        End If
    End Sub

    Private Sub TearDownCaptureRunner()
        If captureRunner Is Nothing Then
            Return
        End If

        Dim runner = captureRunner
        captureRunner = Nothing
        runner.Dispose()
    End Sub

    Private Sub TearDownRecordingSession()
        StopRecordingPreviewRetry()
        TearDownRecordingPreview()
        TearDownCaptureRunner()
        RecordingCatalogService.Instance.CompleteSession(OutputFolderPath)
    End Sub

    Private Sub previewRunner_FrameReady(frame As Bitmap) Handles previewRunner.FrameReady
        ShowPreviewFrame(frame, GetActivePreviewStateText(), Color.DarkGreen)
    End Sub

    Private Sub recordingPreviewReader_FrameReady(frame As Bitmap) Handles recordingPreviewReader.FrameReady
        ShowPreviewFrame(frame, GetActivePreviewStateText(), Color.DarkGreen)
    End Sub

    Private Function GetActivePreviewStateText() As String
        If captureRunner IsNot Nothing Then
            Return If(audioMonitorRunner IsNot Nothing, "Live preview and speaker monitoring active while recording.", "Live preview active while recording. Audio monitor reconnecting...")
        End If

        Return If(audioMonitorRunner IsNot Nothing, "Live preview and speaker monitoring active.", "Live preview active. Audio monitor reconnecting...")
    End Function

    Private Sub ShowPreviewFrame(frame As Bitmap, stateText As String, stateColor As Color)
        If InvokeRequired Then
            BeginInvoke(New Action(Of Bitmap, String, Color)(AddressOf ShowPreviewFrame), frame, stateText, stateColor)
            Return
        End If

        Dim previousImage = previewPictureBox.Image
        previewPictureBox.Image = frame
        previewStateLabel.Text = stateText
        previewStateLabel.ForeColor = stateColor

        If previousImage IsNot Nothing Then
            previousImage.Dispose()
        End If
    End Sub

    Private Sub previewRunner_LogReceived(message As String) Handles previewRunner.LogReceived
        AppendLog(message)
    End Sub

    Private Sub recordingPreviewReader_LogReceived(message As String) Handles recordingPreviewReader.LogReceived
        AppendLog(message)
    End Sub

    Private Sub previewRunner_Exited(exitCode As Integer) Handles previewRunner.Exited
        If hasDisposedResources OrElse IsDisposed Then
            Return
        End If

        If InvokeRequired Then
            Try
                BeginInvoke(New Action(Of Integer)(AddressOf previewRunner_Exited), exitCode)
            Catch
            End Try
            Return
        End If

        If previewRunner IsNot Nothing Then
            previewRunner.Dispose()
            previewRunner = Nothing
        End If

        If captureRunner Is Nothing AndAlso recordingPreviewReader Is Nothing Then
            previewStateLabel.Text = If(exitCode = 0, "Preview stopped.", $"Preview stopped (Exit {exitCode}).")
            previewStateLabel.ForeColor = Color.DarkOrange
            AppendLog($"Preview exited with code {exitCode}.")
        End If
    End Sub

    Private Sub recordingPreviewReader_Exited() Handles recordingPreviewReader.Exited
        If hasDisposedResources OrElse IsDisposed Then
            Return
        End If

        If InvokeRequired Then
            Try
                BeginInvoke(New Action(AddressOf recordingPreviewReader_Exited))
            Catch
            End Try
            Return
        End If

        If captureRunner IsNot Nothing Then
            previewStateLabel.Text = "Recording is running. Preview is reconnecting..."
            previewStateLabel.ForeColor = Color.DarkOrange
            AppendLog("Recording preview disconnected.")
            If recordingPreviewPort > 0 Then
                ScheduleRecordingPreviewRetry(recordingPreviewPort)
            End If
        End If

        If recordingPreviewReader IsNot Nothing Then
            recordingPreviewReader.Dispose()
            recordingPreviewReader = Nothing
        End If
    End Sub

    Private Sub captureRunner_LogReceived(message As String) Handles captureRunner.LogReceived
        AppendLog(message)
    End Sub

    Private Sub audioMonitorRunner_LogReceived(message As String) Handles audioMonitorRunner.LogReceived
        AppendLog($"Audio monitor: {message}")
    End Sub

    Private Sub audioMonitorRunner_Exited(exitCode As Integer) Handles audioMonitorRunner.Exited
        If hasDisposedResources OrElse IsDisposed Then
            Return
        End If

        If InvokeRequired Then
            Try
                BeginInvoke(New Action(Of Integer)(AddressOf audioMonitorRunner_Exited), exitCode)
            Catch
            End Try
            Return
        End If

        If audioMonitorRunner IsNot Nothing Then
            audioMonitorRunner.Dispose()
            audioMonitorRunner = Nothing
        End If

        previewStateLabel.Text = If(captureRunner IsNot Nothing, "Live preview active while recording. Audio monitor reconnecting...", "Live preview active. Audio monitor reconnecting...")
        previewStateLabel.ForeColor = Color.DarkOrange
        AppendLog($"Audio monitor exited with code {exitCode}.")

        ScheduleAudioMonitorRetry()
    End Sub

    Private Sub captureRunner_Exited(exitCode As Integer) Handles captureRunner.Exited
        If hasDisposedResources OrElse IsDisposed Then
            Return
        End If

        If InvokeRequired Then
            Try
                BeginInvoke(New Action(Of Integer)(AddressOf captureRunner_Exited), exitCode)
            Catch
            End Try
            Return
        End If

        StopRecordingPreviewRetry()
        TearDownRecordingPreview()
        TearDownAudioMonitor()
        StopFfmbcFinalizeTimer()

        recordingStartedAtUtc = Nothing
        UpdateRecordingElapsedDisplay()
        AppendLog($"Recording exited with code {exitCode}.")

        TearDownCaptureRunner()
        RecordingCatalogService.Instance.CompleteSession(OutputFolderPath)

        Dim tempOutputFolder = currentRecordingTempOutputFolder
        Dim finalOutputFolder = currentRecordingFinalOutputFolder
        Dim shouldFinalizeWithFfmbc = currentRecordingUsesFfmbcFinalize AndAlso (exitCode = 0 OrElse HasAnyFfmbcTempFiles(tempOutputFolder))

        currentRecordingUsesFfmbcFinalize = False
        currentRecordingTempOutputFolder = Nothing
        currentRecordingFinalOutputFolder = Nothing

        If shouldFinalizeWithFfmbc Then
            AddPendingFfmbcFinalizeSession(tempOutputFolder, finalOutputFolder)
            If exitCode <> 0 Then
                AppendLog("Recording stopped with a non-zero exit code, but valid Sony-compatible temp clips were found. Finalizing them with FFmbc...")
            Else
                AppendLog("Finalizing Sony-compatible MXF clips with FFmbc...")
            End If
            StartFfmbcFinalizeTimer()
            StartBackgroundFfmbcFinalization()
            UpdateFinalizeStatus(tempOutputFolder)
        ElseIf HasPendingFfmbcFinalizeWork() Then
            StartFfmbcFinalizeTimer()
            StartBackgroundFfmbcFinalization()
            UpdateFinalizeStatus(tempOutputFolder)
        Else
            statusValueLabel.Text = If(exitCode = 0, "Idle", $"Stopped (Exit {exitCode})")
            statusValueLabel.ForeColor = If(exitCode = 0, Color.DarkGreen, Color.DarkOrange)
        End If

        UpdateRecorderStatusAccent()
        UpdateUiState(False)
        StartIdlePreview()
    End Sub

    Private Sub DisposeRecorderResources()
        If hasDisposedResources Then
            Return
        End If

        hasDisposedResources = True
        cpuUsageTimer.Stop()
        StopFfmbcFinalizeTimer()
        SaveOperatorSettings()
        ReleaseReservedDevice()
        StopRecordingPreviewRetry()
        TearDownRecordingPreview()
        TearDownAudioMonitor(fast:=True)

        If previewRunner IsNot Nothing Then
            Dim runner = previewRunner
            previewRunner = Nothing
            runner.Dispose()
        End If

        If captureRunner IsNot Nothing Then
            TearDownCaptureRunner()
        RecordingCatalogService.Instance.CompleteSession(OutputFolderPath)
        End If

        If previewPictureBox.Image IsNot Nothing Then
            previewPictureBox.Image.Dispose()
            previewPictureBox.Image = Nothing
        End If
    End Sub
End Class
