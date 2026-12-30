# SoundDeck

A Windows soundboard and mixer that puts your microphone, sound clips and any app's audio into one virtual microphone for Discord, games or OBS.

## How it works

```
Microphone ──┐
Sound clips ─┴─> SoundDeck ──┐
                             ├─> CABLE Input ══> CABLE Output ─> Discord / game / OBS
Spotify, browser, etc. ──────┘

Sound clips + routed apps ──> your headset (never your own mic)
```

SoundDeck does not include an audio driver. It uses [VB-CABLE](https://vb-audio.com/Cable/), donationware by VB-Audio, which you install separately.

## Setup

You need Windows 10 version 2004 or later (64-bit).

1. Download VB-CABLE, extract the zip, run `VBCABLE_Setup_x64.exe` as administrator, then restart.
2. In Windows Sound settings, check that your headset is still the default output and input. The installer can change both.
3. Build and run SoundDeck (below).

## Use

| Where | Set it to |
|---|---|
| Discord or game: input device | CABLE Output (VB-Audio Virtual Cable) |
| Discord or game: output device | Your headset, **not** CABLE Input, or callers hear themselves |
| An app you want others to hear: output device | CABLE Input |

Keep SoundDeck open while you use CABLE Output as your mic. If clips or music cut out in Discord, turn off its noise suppression.

## Build

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish SoundDeck -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o App
```

This creates `App\SoundDeck.exe`, which needs the .NET 8 Desktop Runtime.

## Test

```powershell
dotnet run --project SoundDeck.Tests
```

`dotnet run --project SoundDeck.Tests -- devices` lists audio devices. The `live` and `mic` modes in `SoundDeck.Tests/Program.cs` test real audio streams using those device IDs.
