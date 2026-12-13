# WalkTalk

Offline speech-to-text for Windows. Speak, and WalkTalk types what you said into the text fields of other apps: a chat box, a browser, Notepad, VRChat's chatbox or Twitch chat. Speech recognition runs on your own PC with [Whisper](https://github.com/openai/whisper), on the GPU when there is one, and no audio ever leaves the computer.

WalkTalk can also learn your voice: read a set of sentences aloud and it retrains its speech model on your accent and the way you pronounce words.

![WalkTalk just opened, in the dark theme](docs/images/main.png)

## Features

- **Live dictation.** Each sentence is written out as soon as you pause, into every field you switched on.
- **No phantom phrases.** Whisper tends to "hear" video sign-offs in breathing, typing or quiet: "Thank you.", "Thanks for watching!", "Bye.", "Merci d'avoir regardé"... WalkTalk only passes on audio where the Silero voice detector hears a voice, and drops a sentence that is nothing but one of these phrases when Whisper wasn't sure of it (a "thank you" you say clearly still goes through). The list covers English, French, Spanish, Portuguese, Italian, German and Dutch. Subtitle credits ("Subtitles by the Amara.org community") and sound captions ("[Music]") are removed too, and when Whisper gets stuck repeating a word or sentence, the repeats are cut back to five (a runaway loop like "Zzzzzz…" is dropped).
- **Only my voice.** A switch above the microphone list that makes WalkTalk write only what *you* say. A speaker recognition model compares each sentence with the ones you read in Voice training, and ignores videos, games and other people, even when they are as loud as you. It needs at least 5 sentences read aloud (no training, so any PC will do). Switch it off, even while listening, when a friend wants to talk too.
- **Any app.** Click "Add field", then click a text box in any app. WalkTalk remembers it and writes there, optionally pressing Enter after each sentence.
- **VRChat chatbox.** Sends each sentence to VRChat through OSC (127.0.0.1:9000), with the typing bubble while you speak.
- **Twitch chat.** Connect your Twitch account (OAuth, in your browser) and each sentence is posted in the channel of your choice. The sign-in is stored encrypted for your Windows account only. With an OBS text template on, "I'm streaming" stops listening by itself when your stream ends.
- **Kick chat.** The same for Kick: connect your Kick account (approved in your browser) and each sentence is posted in the channel of your choice, with "I'm streaming" to stop listening when your Kick stream ends. The sign-in is stored encrypted for your Windows account only.
- **Foldable cards.** Fold any card in the sidebar to just its name and switch.
- **Funny mode.** The angel button next to Language (it turns into a demon when you hover it) holds playful changes to what you say: **Pirate** talk (ahoy, matey, arr), **Drunk** talk (stretched vowels, slurs, hiccups) and **UwU** (ported from the rules of [uwuify](https://github.com/Daniel-Liu-c0deb0t/uwu) by Daniel Liu, MIT License). Switch each on yourself, or let viewers turn one on for a few minutes by redeeming its reward on Twitch (channel points) or Kick. Several can be on at once.

  ![The Funny window with UwU switched on](docs/images/funny-mode.png)

- **Voice commands.** Say "Clean" to empty the fields, or "Send" / "Enter" to press Enter. Say "Twitch on" / "Twitch off" or "Kick on" / "Kick off" (also "Turn on Twitch", "Turn Kick chat off"...) to switch those chats, and "Stop listening" to stop the microphone. These are carried out, never sent anywhere.
- **Word hints.** Names and terms Whisper should spell exactly (usernames, games, jargon).

  ![The word hints window with a few names in it](docs/images/word-hints-window.png)

- **Word replacements.** Search the words the model knows and write something else in their place: an abbreviation, slang, an emoji.

  ![The word replacements window: "by the way" is written "btw"](docs/images/word-replacements.png)

- **Censor slurs.** A switch in Word replacements that adds a built-in list of words under your own, each written as `****` with one asterisk per letter (and read aloud as "bleep"). The gear beside it chooses what is censored: ethnicity, LGBTQ+, disability, sexism, swearing, sexual words, self-harm and threats (swearing and sexual words are off until you turn them on). It covers English in every language, plus French, Spanish, Portuguese, Italian, German and Dutch when you speak them. Your own replacements always win, and the ✕ on a word stops censoring it. The words stay covered until you press **Show words**, so you can open the window on stream.

  ![Censor slurs switched on, with its settings open: a switch for each category](docs/images/censor-slurs.png)

- **OBS overlay.** Shows each sentence on your stream through OBS Browser Sources, with as many text templates as you like, each styled your way: size, box (auto width/height, padding), font (any font on your PC, a font file you add, or Google Fonts you search and install), weight, size, color, letter case, alignment, line height, text shadow, outline, background (color, gradient, picture, or a 9-slice frame picture whose corners keep their size), border, an avatar (a picture placed anywhere that swaps to an active picture while a sentence is written, with opacity, duration and transition), text animation (character or word reveal, intervals, clear animation, replace the previous sentence) and sounds (typing, new sentence, show, hide, built-in or your own files, each with its volume), with a live preview.

  ![The OBS overlay window with two text templates](docs/images/obs-overlay.png)

  ![Editing a text template, with its live preview](docs/images/obs-text-template.png)

- **Read aloud (TTS).** Optionally reads each sentence back with a natural Kokoro voice, also offline.
- **Voice training.** Retrains the model on your recordings so it understands your accent better (see below).
- **Dark and light themes.**

## Requirements

- Windows 10 (1809) or later, 64-bit
- A microphone
- Internet the first time, to download the speech model (about 1.6 GB). Dictation then works offline.
- Optional: a GPU with Vulkan support (NVIDIA, AMD or Intel) for fast transcription. Without one, WalkTalk runs on the CPU.
- Voice training only: an NVIDIA graphics card with at least 3.5 GB of memory and an up-to-date driver.

## Install

1. Download `WalkTalk-Setup-<version>.exe` from the [latest release](https://github.com/AnthonyArade/WalkTalk/releases/latest).
2. Run it. It installs for your Windows account only and needs no administrator rights.

The installer is not code-signed yet ([code signing policy](#code-signing-policy)), so Windows SmartScreen may warn "Windows protected your PC". Choose **More info**, then **Run anyway**.

Everything the app needs is in the installer. These larger parts download the first time they are needed:

| What | When | Size |
|---|---|---|
| Speech model (turbo) | first Start listening | about 1.6 GB |
| Text-to-speech voices | first time TTS is turned on | 334 MB |
| Voice recognition | first time Only my voice is turned on | 25 MB |
| Training tools (a private Python with PyTorch) | first voice training | about 5 GB |

Models, settings and recordings are kept in `%LOCALAPPDATA%\WhisperStt`. Uninstalling asks whether to delete them.

## Getting started

1. Pick your microphone, a model and your language in the toolbar.
2. Click **Add field**, then click the text box you want to write into, in any app.
3. Click **Start listening** and speak. Pause briefly at the end of each sentence.

Click **Stop** when you are done: the model is unloaded to free the graphics card for games and other apps.

### OBS overlay

1. Click the OBS logo next to the theme button, then **+** to add a text template.
2. In OBS: **Sources**, **+**, **Browser**. Paste the text template's address from WalkTalk (`http://127.0.0.1:7480/c/…`) and set Width and Height to its size.
3. Style it in WalkTalk; the preview and OBS update as you change it. Each text template has its own switch, so you can keep several looks and turn them on as needed.

Templates made in Curses (`.cursestmp` files) can be brought in: click **Import a template**, or drop the file on the OBS overlay window. Each text element becomes a text template, with its size, text style, font, box picture, sounds and timing; an image element becomes its avatar.

The overlay is served from your own PC only (127.0.0.1), on port 7480 unless you change it at the bottom of the text template list. A Google font must be installed in WalkTalk to appear in OBS; installed fonts and background pictures are kept, so the overlay also works offline.

### Models

| Model | Size | Notes |
|---|---|---|
| tiny, base | 75 to 150 MB | fastest, least accurate |
| small | 490 MB | a good choice on the CPU |
| medium | 1.5 GB | |
| turbo | 1.6 GB | the default: fast on a GPU and accurate |
| large | 3.1 GB | most accurate, slowest |
| my voice | | appears once you have trained a voice model |

## Voice training

Voice training adapts the speech model to how *you* speak, which helps most with accents and words you pronounce your own way.

1. Open **Voice training** (stop listening first).
2. Choose your language and how many sentences to use (20% to 100%, with the estimated training time for each).
3. Read the sentences aloud. You can stop and continue later. You can also add sentences of your own, with names and words you really say.
4. Click **Train my voice model**. A full training takes about 10 minutes on an 8 GB RTX 3050.
5. WalkTalk shows the standard model and your trained model side by side on sentences kept apart for the test. Use the new model only if you like the result.

**How it works:** WalkTalk trains small LoRA adapters on Whisper's attention layers with your recordings, then merges them into a normal Whisper model file. One sentence in five is held back first to find how long to train before the model starts memorising; then it trains again on every recording.

**Fixing mistakes as you go:** while you dictate with your voice model, the ten latest sentences show a **Review** button. If one was written wrong, press it, type what you actually said and save. Then press **Teach my voice model**: a short training of a minute or two adds the correction to your model. For a word that keeps coming out wrong, correct it a few times; each recording is a little different, and that is what teaches the model the word.

Everything stays on your PC: recordings, training and the resulting model.

## Building from source

Requirements:

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php), for the installer only (`winget install JRSoftware.InnoSetup`)

```powershell
# Build everything
dotnet build WhisperStt.slnx -c Release

# Run the app
dotnet run --project src\WhisperStt.Desktop

# Build the installer: publishes into publish\app, then creates publish\WalkTalk-Setup-<version>.exe
.\build-installer.ps1
```

### Project layout

| Folder | What it is |
|---|---|
| `src/WhisperStt.Core` | Speech recognition, microphone, voice detection, models, voice training, VRChat and Twitch |
| `src/WhisperStt.Desktop` | The WPF app (WalkTalk) |
| `src/WhisperStt.Cli` | A small command-line tool: transcribe a file or record from the microphone |
| `tests/UiChecks` | Drives the real window off-screen on a sandbox copy of the data, and saves screenshots (the `readme` mode takes the ones in `docs/images`) |
| `tests/ModelChecks` | Compares how models write one recording and altered copies of it |
| `installer` | The Inno Setup script |

The test tools never touch your real settings or recordings: they work on folders you give them. See the top of each `Program.cs` for usage.

### Built with

- [Whisper.net](https://github.com/sandrohanea/whisper.net) (whisper.cpp) with the Vulkan runtime, and the Silero voice detector
- [NAudio](https://github.com/naudio/NAudio) for the microphone
- [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) with [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) for text-to-speech
- [WeSpeaker](https://github.com/wenet-e2e/wespeaker)'s ResNet34 speaker recognition model, trained on [VoxCeleb](https://mm.kaist.ac.kr/datasets/voxceleb/) ([CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)), for Only my voice
- [PyTorch](https://pytorch.org) and [openai-whisper](https://github.com/openai/whisper) for voice training

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

- Speech recognition, voice recognition, text-to-speech and voice training run entirely on your PC. No audio ever leaves it.
- The text of a sentence is sent only to the destinations you switch on: Twitch chat (to Twitch, once you connect your account), Kick chat (to Kick, likewise), VRChat (to the game on your own PC) and the OBS overlay (served on your own PC only).
- The other connections are downloads you start: the speech model (from Hugging Face, through Whisper.net), the text-to-speech voices and the voice recognition model (from GitHub), the voice-training tools (from nuget.org and pytorch.org), and Google Fonts when you search for or install one (from fonts.google.com).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [AnthonyArade](https://github.com/AnthonyArade)
- Approvers: [AnthonyArade](https://github.com/AnthonyArade)

Releases are built from this repository by [GitHub Actions](.github/workflows/build.yml), and every signing request is approved by hand.

## License

[MIT](LICENSE)

## Known limitations

- Windows only.
- Voice training needs an NVIDIA graphics card.
- Releases are not code-signed yet (see [Code signing policy](#code-signing-policy)), so SmartScreen or Smart App Control may warn about or block them.
- A voice command only works when said on its own: pause briefly before and after it.
- **Only my voice** can miss a very short word (under half a second), and loses part of what you say while someone as loud as you talks over you. A voice very close to yours may get through.
- Sentences Whisper invents in the middle of real speech can still get through.

### Building with Kick

Kick's sign-in needs the app's client secret, so it isn't in this repository. To build WalkTalk with Kick, create an app on kick.com (Settings > Developer, with two-factor authentication on), with the redirect URL `http://localhost:53134/kick/callback` and the scopes `user:read`, `channel:read` and `chat:write`. Then copy `kick-app.example.props` to `kick-app.props` (git-ignored) and paste the app's client ID and secret into it. Without that file the Kick card says it isn't available in that build.
