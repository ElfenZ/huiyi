# Synthesize neutral Mandarin directly to WAV. No playback, recording, or network.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $installed = $voice.GetInstalledVoices() | Where-Object {
        $_.Enabled -and $_.VoiceInfo.Culture.Name -eq 'zh-CN' -and $_.VoiceInfo.Name -like 'Microsoft * Desktop'
    } | Sort-Object { $_.VoiceInfo.Name -ne 'Microsoft Huihui Desktop' } | Select-Object -First 1
    if (-not $installed) { throw 'No installed Microsoft zh-CN desktop voice; existing WAVs left untouched.' }
    $voice.SelectVoice($installed.VoiceInfo.Name)
    $voice.Volume = 100
    $voice.Rate = -1
    $format = [System.Speech.AudioFormat.SpeechAudioFormatInfo]::new(16000,
        [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
        [System.Speech.AudioFormat.AudioChannel]::Mono)
    # Windows PowerShell reads UTF-8 without a BOM as ANSI, so the transcript is a separate UTF-8 file.
    foreach ($part in @('SpeakerPreview', 'CalibrationSpeech')) {
        $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "$part.zh-CN.txt"), [Text.Encoding]::UTF8).Trim()
        $voice.SetOutputToWaveFile((Join-Path $PSScriptRoot "$part.wav"), $format)
        $voice.Speak($text)
        $voice.SetOutputToNull()
    }
    Write-Output $installed.VoiceInfo.Name
} finally { $voice.Dispose() }
