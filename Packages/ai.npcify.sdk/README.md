# Npcify Unity SDK (`ai.npcify.sdk`)

<!-- public:start -->
Unity Package Manager (UPM) client for embedding Npcify AI characters into Unity 2022.3+ and Unity 6 3D games.

## Features

- **NPCP v1.0 Binary Performance Codec (`NpcifyPerformanceCodec`, `NpcifyMsgPack`)**: Zero-dependency C# implementation of the 24-byte NPCP envelope, IEEE 802.3 CRC-32 validation, bounded GZip decompression, and strict MessagePack wire subset validation.
- **Offline Baked Conversations (`NpcifyBakedConversation`)**: Load `.npcp` baked conversation assets (`npcify.baked-conversation`) with embedded WAV/PCM audio, cycle/parent/option validation, and instant offline branching (`Start()`, `Select()`, `Reply()`, `Worldline()`).
- **Live conversations** — Since 0.11.0 `NpcifyApiClient` opens conversations with a scoped key. All player lines use the Actor Protocol. WebGL uses the browser WebSocket.
- **Layered Facial Expression & Viseme Mixer (`NpcifyFacialMixer`, `NpcifyVisemePlayer`)**: Multi-layer blending (`Emotion`, `Viseme`, `Blink`, `Gaze`), exponential smoothing, blinks as people do ([Blinks](#blinks)), coarticulated viseme scheduling, and automatic alias resolution across VRM 1.0 (`aa`, `ih`, `ou`, `ee`, `oh`, `happy`), VRM 0.x (`A`, `I`, `U`, `E`, `O`, `Joy`), and ARKit/Fcl blendshapes.
- **Unity `MonoBehaviour` Integration (`NpcifyCharacter`)**:
  - Real-time access to `Root`, `Animator`, `SkinnedMeshRenderers`, `Meshes`, `Materials`, and humanoid bones via `GetBone(HumanBodyBones)`.
  - Spatial 3D `AudioSource` playback with automatic WAV/PCM16/Float32 `AudioClip` construction and live RMS amplitude analysis. See [Spatial voice](#spatial-voice).
  - Real-time `Speech` state (`Speaking`, `Thinking`, `CurrentSpeech`, `CurrentText`, `RevealedText`, `Options`, `Cursor`) and `Expressions.MouthOpenness`.
  - Custom Unity Editor Inspector (`NpcifyCharacterEditor`) to import `npcify-unity-sdk.json` exported from the Npcify dashboard and auto-bind avatar rigs.
  - Voice input: push-to-talk key or UI button, `StartListening` / `StopListeningAsync` / `CancelListening`, and the `InputModes` configuration. See [Voice input](#voice-input).
  - Live motion: the generated body motion of each reply on a UniVRM 1.0 model, and `PrepareLiveMotionAsync()`. See [Live motion](#live-motion).
  - Streamed replies: a reply starts to play when the audio of its first block is complete, before the reply is complete. See [Streamed replies](#streamed-replies).
  - Sight: the character sees the game view or a webcam, and its replies use what it sees. See [Sight](#sight).
  - SDK player memory: `MemoryIdentifier` / `SetMemoryIdentifier(id)` isolates memories per player when **SDK Player Memory** is enabled in **Export → Unity**, or shares the character owner's **Dashboard → Memory** bucket when left empty (facts only; earlier chats are remembered only for a non-empty ID). Give each player a stable ID and start a new conversation when the player changes.

## Installation

### Option 1: UPM Scoped Registry (`Packages/manifest.json`)

Add the Npcify scoped registry and `ai.npcify.sdk` to `Packages/manifest.json`:

```json
{
  "scopedRegistries": [
    {
      "name": "Npcify",
      "url": "https://npcify.ai/sdk/unity/registry",
      "scopes": ["ai.npcify"]
    }
  ],
  "dependencies": {
    "ai.npcify.sdk": "0.13.0"
  }
}
```

### Option 2: Download `.tgz` Tarball

Download the latest UPM package tarball from `https://npcify.ai/sdk/unity/latest` (or a specific version from `https://npcify.ai/sdk/unity/app/0.13.0`), then in Unity open **Window > Package Manager > + > Install package from tarball...** and select the downloaded `ai.npcify.sdk-<version>.tgz` file.

## Quick Start (3D Game Integration)

```csharp
using Npcify.Sdk.Models;
using Npcify.Sdk.Unity;
using UnityEngine;

public sealed class NpcifyGameExample : MonoBehaviour
{
    [SerializeField] private NpcifyCharacter character;
    [SerializeField] private Transform playerCamera;
    [SerializeField] private Transform propPrefab;

    private async void Start()
    {
        character.Configure(new NpcifyOptions
        {
            BaseUrl = "https://api.npcify.ai",
            CharacterId = "<character-id>",
            ApiKey = "<paste-your-scoped-api-key>",
        });

        character.RefreshAvatarBindings();
        character.LookAt(playerCamera);

        var rightHand = character.GetBone(HumanBodyBones.RightHand);
        if (rightHand != null && propPrefab != null)
        {
            Instantiate(propPrefab, rightHand, false);
        }

        character.OnCharacterRevealed += (revealedText, cue) =>
        {
            Debug.Log($"Subtitle: {revealedText}");
        };

        character.SetEmotion("happy", 0.6f);
        character.PlayAnimation("Greeting", loop: false);
        await character.SpeakAsync("Welcome to the realm! How can I help you?");
    }

    private void Update()
    {
        var openness = character.Expressions.MouthOpenness;
        var speaking = character.Speech.Speaking;
    }
}
```

## Speech Audio, Threading and Conversations

- Speech audio arrives as MPEG bytes (baked conversations and streamed replies)
  or as a signed URL (the Actor result of a turn). `NpcifyCharacter` loads both
  with `UnityWebRequestMultimedia` before the block or the staging starts, so
  audio, visemes and the typewriter text start together. WAV and raw PCM bytes
  still decode in C#.
- Unity's MP3 decoder makes clips that are longer than their MP3 audio: zero
  samples after the last frame (2 to 7 frames, 52 to 183 ms, for replies of 3
  to 15 s). For an MP3 with a LAME tag, the clip also starts with a silent tag
  frame and the encoder delay (2257 samples, 51 ms at 44.1 kHz). Since 0.6.2
  `NpcifyCharacter` reads the frames of the MP3 bytes and plays and measures
  only the samples of the MP3 audio, as minimp3, FFmpeg and the server count
  them. The `AudioClip` keeps all samples of the decoder.
- The async methods (`CreateConversationAsync`, `SpeakAsync`, `ReplyAsync`,
  `StartBakedConversationAsync`) resume on the caller's synchronization context,
  that is the Unity main thread.
- `AttachBakedConversation(byte[])` loads a baked `.npcp` asset at run time, for
  example from `StreamingAssets`. `ResetConversation()` stops speech and starts
  the next conversation from the opening.
- `OnAnimationRequested(animationId, loop)` reports the animation cues of a
  staging. Play them with your own animation system (for example UniVRM
  `Vrm10AnimationInstance` for the character's VRMA files). An `Animator` with a
  controller that has a state of that name also plays it. `loop` is true for
  the idle animation and for an animation that was made as a loop; play every
  other animation once. When you repeat a clip that ends in another pose than
  it starts, crossfade into the next cycle: a plain repeat jumps.
- The download URL of the character's idle animation
  (`GetVrmaDownloadUrlAsync(idleAnimationId)`) gives a copy of the VRMA that
  loops without a jump: when the clip ends in another pose than it starts (a
  gesture), its last quarter (at most one second) goes back to its first pose
  with its first velocity. Play it in a loop as it is. The other animations
  come as they are.

## Streamed Replies

Since 0.6.0 a reply plays while the server makes it, as in the Web SDK. The first
dialogue block plays when its audio is complete; the next blocks follow without
a gap and without a repeated block.

- **Actor Protocol** — Join the conversation room and connect a player
  before sending a line. The result arrives as an NPCP staging on
  `actor:line_result`. A lost socket or session (`actor:error`, a `stopped`
  status, the receipt `not_current`) and a busy turn (409, 502 to 504) send the
  line again with the same UUID and parent staging. The line ends with its
  result, a refusal (`ACTOR_LINE_TOO_LONG`, `ACTOR_LINE_REFUSED`,
  `ACTOR_ACCESS_DENIED`), a leave of the conversation (`ACTOR_SESSION_CLOSED`),
  or the time bounds of the Web SDK: 120 s from the send (`ACTOR_LINE_TIMEOUT`),
  25 s for a refused connect or a busy turn.
- **Audio:** the speech of a block arrives as MP3 chunks. When the chunks of a
  block are complete, `NpcifyCharacter` decodes them (`Runtime.BlockAudioPreparer`)
  and the block can start. The last block can play while the server still
  aligns its lip-sync: later revisions add to its visemes and text timing. A
  block whose chunks did not arrive plays the stored audio of the Actor result.
- **Clock:** while the server aligns the last block, its estimated end can come
  before the end of its audio. The block then plays to the end of its decoded
  audio (the length of its MP3 audio, not of the `AudioClip`): the staging
  clock, and with it the live motion frames, runs on with the voice. The part without lip-sync has a neutral mouth
  until a later revision adds its visemes and text timing at the current time.
  At the end of its audio, a block that is not final waits for its final
  version, which ends it at its end time; when the clock already passed that
  time, the block ends at once, without a jump back. At the end of the ready
  blocks the reply waits with a neutral mouth until the next block can play. The
  staging clock and the live motion frames wait too.
- **Events:** `OnSpeechStart` fires when the first block plays. `OnSpeechEnd`
  fires once, after the last block and when the reply options are known. The
  task of `SpeakAsync` or `ReplyAsync` completes with the Actor result, after the
  reply started to play, and gives the same staging object as `OnSpeechStart`
  and `OnSpeechEnd`. The reply can play before the task completes: use
  `OnSpeechStart` to show its text.
- **Recovery** — After a disconnect, the player rejoins the conversation.
  A stored reply can play from its final result without any streamed blocks.
  `StopSpeaking()` stops the current playback.
- **Failures:** the failed request is the failure of the turn: the task fails
  with its error. An `error` event of the stream only stops the reply earlier;
  the server does not send one for every failure. When the SDK retries the
  request and the server runs the turn again, the new run plays from its start.
  An older reply never plays over a newer one.
- **Options:** `streamReplies` (Inspector) or `NpcifyOptions.StreamPlayback`
  disables early playback. All live turns still use Actor Protocol. `NpcifyApiClient.TurnTimeout` (120 s) limits a turn
  request: the server answers after it aligned all the speech of the reply.
  `Runtime.OnStreamLog` reports when the first revision, the first audio and the
  playback of each streamed reply came, and the audio length of a pending block.
- **Own integrations:** a runtime with a `StagingPreparer` but no
  `BlockAudioPreparer` plays each reply after its Actor result, as before. A host
  that decodes the audio gives its length with `Runtime.BlockAudioLength`: for
  MP3, the length of the MP3 audio, not of the decoder output (Unity's decoder
  adds samples). The runtime measures WAV and PCM audio itself. Without a length, the clock of a
  pending block waits at its estimated end. A host
  that plays the audio itself stops the voice of the current block on
  `Runtime.OnSpeechStopped` (the runtime stopped the reply: a failed turn, a
  turn that the server runs again, a newer reply).

## Voice Input

The player can talk to the character when its owner turned voice input on
(the STT tab of the character in the dashboard). The microphone records while the
player holds a key or a button; at the release the recording goes to the
server, and its text becomes the player's message. The runtime reads the
character's info once before the conversation starts; with voice input off,
listening throws `NpcifyInputModeException` and nothing is recorded or sent.

- **Trigger:** set `PushToTalkKey` in the Inspector (legacy Input Manager), add
  `NpcifyPushToTalkButton` to a UI element (needs `com.unity.ugui`), or call
  `BeginPushToTalk()` and `EndPushToTalk()` from your own input, for example an
  Input System action. A press shorter than 0.3 s, or a release before the
  microphone gave any audio (a permission prompt, a slow device), sends
  nothing and raises `PushToTalkShortPress`: show "hold to talk". A release
  after the microphone started sends what it recorded. Focus loss cancels the
  recording.
- **By code:** `StartListening(options)` starts recording and its task gives the
  result when listening ends: `StopListeningAsync()`, `MaxDurationSeconds`
  (30 s at most) or `EndOnSilenceSeconds` (stop after this much silence that
  follows speech). `CancelListening()` discards it. Example: listen when the
  character stops speaking.

  ```csharp
  character.OnSpeechEnd += _ => character.StartListening(new NpcifyListeningOptions
  {
      EndOnSilenceSeconds = 0.8f,
      MaxDurationSeconds = 10f,
  });
  character.TranscriptReceived += text => Debug.Log($"Player: {text}");
  ```

- **Input modes:** `InputModes` (Inspector or `NpcifyOptions.InputModes`) is a
  list of `Options`, `Text` and `Voice`; one mode forces it. Empty: every mode
  that the character permits. A baked conversation permits only `Options`, a
  character without custom replies permits only `Options`, and `Voice` needs
  the character's voice input; another configuration throws
  `NpcifyInputModeException`. With `InputModes` set,
  `SpeakAsync` (typed text) needs `Text`, `ReplyAsync` needs `Options` or
  `Text`, and listening needs `Voice`.
- **Language:** `speechLanguage` is an optional hint (`ja`, `zh`, `en`). Without
  it the server detects the language.
- **Microphone:** the SDK records with `UnityEngine.Microphone` at 16 kHz and asks
  for the permission on the first recording (iOS and Android). Set
  **Player Settings > Microphone Usage Description** for iOS. Unity WebGL has no
  microphone; use the web SDK there.
- **Transport:** the audio streams on the conversation socket while the player
  speaks, from 0.3 s on. When the stream gives no text (no connection, a
  timeout, a refusal), the SDK sends the same recording as one WAV file to
  `POST /conversations/:id/speech`. The server charges each recognition to the
  character owner at the provider's price.
- **Own microphone:** `NpcifyCharacterRuntime.StartRecording(options)` gives a
  recording that takes your samples (`Push`); `FinishRecordingAsync` ends it.

## Live Motion

When the owner of a character turns **Live motion** on, the server generates
the body motion of each reply and streams it as pose frames. The SDK plays them on a
UniVRM 1.0 model; for any other character it keeps the prepared animation
clips.

- **Model:** `NpcifyCharacter` finds the `Vrm10Instance` of its avatar root and
  adds `NpcifyVrm10LiveMotion` (assembly `Npcify.Sdk.Runtime.UniVrm`, compiled
  when the project has `com.vrmc.vrm` 0.131 or later). Load the model with
  `ControlRigGenerationOption.Generate`, and access `Vrm10Instance.Runtime` once
  right after loading, before you rotate or animate the model: UniVRM keeps the
  bone rotations of that moment as the T-pose.
- **Animation:** play idle and other animations as before, as a VRMA
  (`Vrm10Runtime.VrmAnimation`) or with an Animator. The live pose blends over
  them in UniVRM's update (in over 0.3 s, out over 0.5 s), before the spring
  bones.
- **Warm-up:** call `PrepareLiveMotionAsync()` when the player shows that they
  will reply, for example when the reply field gets focus or the player opens
  the conversation with a talk key. Push-to-talk calls it at the press. It runs
  once per conversation and costs the character owner only when the character
  has live motion on.
- **Options:** `liveMotion` (Inspector, or `NpcifyOptions.LiveMotion.Enabled`)
  turns it off; `liveMotionRootMode` `World` keeps the generated hips movement
  (default `Anchored`: the character stays where you put it).
- **State:** `LiveMotion.Weight`, `LiveMotion.GetStats(stagingId)` (frames
  received and played, the staging time of the first played frame),
  `Runtime.OnMotionFrames` and `LiveMotionReady`.
- **Other rigs:** implement `INpcifyLiveMotionTarget` and set
  `LiveMotionTarget`; `NpcifyLiveMotionRig` maps the frames onto your rig from
  its T-pose positions.
- **Transport** — Motion frames share the conversation socket with the
  player line and its streamed reply. A refusal stops reconnect attempts
  for the named conversation.

## Appearance Variants

A staging can change the character's appearance variant with a
`switch_variant` tool call.
Give each variant a model in `variantBindings` (Inspector): a variant key and an
avatar root under the character. At a change `NpcifyCharacter` makes the root of
the next variant active, the others inactive, and raises `OnVariantChanged`.

A change of variant changes the model only. The motion continues on the next
model (SDK 0.8.1 and later):

- **Animator:** the next model's `Animator` takes the state of the previous one:
  the state and its normalized time on each layer, a crossfade in progress at
  its progress, the layer weights, the speed and the float, int and bool
  parameters (not the triggers). A layer whose controller has not got the state
  keeps its own state. `NpcifyAnimatorHandover` does this; call it yourself when
  you change models in other ways.
- **UniVRM 1.0:** the next model plays the live pose from its first frame, and it
  plays the VRMA (`Vrm10Runtime.VrmAnimation`) of the previous model when you
  gave it none. Each spring joint at the same path under the next model takes
  the spring state (bend and speed) of that joint of the previous model; the
  other joints keep their own state. Only models of UniVRM's shared
  `FastSpringBoneService` (the default) take part. The SDK writes the next
  model's pose in the frame of the change.
- **Live motion:** the weight and the pose continue; the change applies after the
  live pose of its frame.
- **Other rigs:** implement `INpcifyLiveMotionHandover` on your
  `INpcifyLiveMotionTarget` to continue your own state.

Load each variant model as the first one (control rig, `Vrm10Instance.Runtime`
before rotation), parent it under the character and make it inactive.

## Sight

When the owner of a character turns **sight** on in its Vision tab, the
character can see: the SDK sends frames of the game view or of a webcam on the
conversation stream, the server describes each frame with the owner's vision
provider, and the character reads the observations of the last 60 s in its
next reply. The owner pays each frame.

```csharp
await character.CreateConversationAsync();
if (character.SightState == NpcifySightState.Off)
{
    character.OnSight += observation => Debug.Log(observation.Summary);
    await character.StartSight(new NpcifySightOptions { Camera = Camera.main });
}
```

- **State:** `SightState` is `Unavailable` until the character info turns
  sight on (the runtime reads it when a conversation starts), and in a baked
  conversation; then `Off`, `Starting` or `On`. `OnSightState(state, error)`
  reports each change; `error` is the `NpcifySightException` that stopped sight
  or its start.
- **Source:** `NpcifySightOptions.Camera` (its target texture, or the screen at
  the end of the frame when it renders to the screen), `RenderTexture` (for
  example the target of a camera at the character's eyes), or no source: the
  screen, with the UI. These frames have the source `game`. A webcam
  (`WebCam`, source `camera`) needs the scripting define `NPCIFY_SIGHT_WEBCAM`:
  Unity adds the camera permission to an Android build, and a macOS or iOS
  build needs a **Camera Usage Description**, when a script uses
  `WebCamTexture`. A webcam that does not play yet starts after the camera
  permission, and stops with sight; a webcam that plays stays yours.
- **Frames:** the GPU scales the picture to fit inside 640 x 360, and
  `AsyncGPUReadback` reads it without a stall. A worker thread encodes the
  JPEG (`ImageConversion.EncodeArrayToJPG`, quality 70, then 50 once above
  200 KiB). Every 250 ms the SDK compares a 32 x 18 luma grid (mip 5 of a
  1024 x 576 copy) with the last one: a mean change above `MotionThreshold`
  (8 on 0 to 255) sends a frame when one second passed since the last frame;
  else a frame goes every `IntervalMs` (5000, at least 1000). One frame waits
  for its acknowledgement at a time. No frames while the application is paused;
  a disabled component stops sight. The profiler markers `Npcify.Sight.Grid` and
  `Npcify.Sight.Frame` show the main-thread work.
- **Codes:** `SIGHT_DISABLED`, `INSUFFICIENT_POINTS`,
  `CONVERSATION_ACCESS_DENIED` and `SIGHT_SOURCE_ENDED` stop sight and go to
  `OnError` and `OnSightState`. After `SIGHT_DISABLED` the state is
  `Unavailable` until the next conversation reads the character info again.
  Other codes, a timeout (20 s) and a lost connection skip the frame; after a
  lost connection the next frame joins the conversation again first.
  `StartSight` faults with `SIGHT_DISABLED`, `CONVERSATION_REQUIRED`,
  `SIGHT_ALREADY_STARTED`, `SIGHT_SOURCE_UNAVAILABLE`, `CAMERA_UNAVAILABLE`,
  `CAMERA_PERMISSION_DENIED`, or the code of a failed join.
- **Events:** `OnSight` gets the observations of the current conversation
  (`Summary`, `People`, `Persons`, `Text`, `Model`, `CostPoints`). `StopSight`,
  `ResetConversation` and the end of the component stop sight.
  `Runtime.OnStreamLog` notes the size and the acknowledgement of each frame.
- **Transport:** the frames go on the conversation stream as the binary
  Socket.IO event `conversations:sight`.

## Spatial Voice

The voice is 3D by default (`spatialAudio`): it comes from the character, with
left/right panning and distance falloff. An `AudioSource` that the SDK adds has
linear rolloff, full volume within `voiceMinDistance` (2.5 m) and silence at
`voiceMaxDistance` (30 m). Put your own `AudioSource` on the character to use
other settings; the SDK keeps its distances and rolloff. Turn `spatialAudio` off
for a 2D voice, for example in a menu or a phone call.

Unity hears from the `AudioListener`, usually on the main camera. In a
third-person game with a far camera, you can move the listener to the player
character, so that the distance to the NPC sets the volume.

## Blinks

The face blinks as people do, by the rules of the Web SDK and the rendered
video (`NpcifyIdleBlinks`):

- The interval between two blinks is irregular: 3.2 s in the middle, 1.2 s at
  least, 9 s at most (about 17 blinks a minute). While the character speaks
  (visemes play), the intervals are a quarter shorter.
- A blink takes 300 ms: the lids close in 80 ms, stay closed for 50 ms and open
  in 170 ms, fast at first and slowly at the end. One blink takes 0.85 to 1.25
  times that length. A second, shorter blink follows 12 % of the blinks.
- A blink goes with a movement. `NpcifyCharacter` asks for one when an
  animation starts (`PlayAnimation`, a staging cue or a new state of the
  `Animator`: 9 in 10), on the return to the idle animation (6 in 10), at the
  start of live motion (9 in 10), at a fast turn of the head bone (none below
  8 degrees, always from 30 degrees, measured against the direction of 0.3 s
  ago) and at a large gaze shift of `LookAt` (the same numbers).
- No movement starts a blink while one plays or within 0.6 s after one.
  Requests less than 0.5 s apart count as one movement with the largest
  chance.
- A cue on `blink`, `blinkLeft` or `blinkRight` stops the idle blink while it
  plays. The blink plays in full with every emotion.

A game that plays its own animations calls `NoteAnimationStarted(animationId)`
when it starts one, for example the return to idle at the end of a gesture.
The idle animation is the character's `idleAnimationId` ("idle" until the
character info is read). `RequestBlink(chance)` asks for a blink at any other
movement. Turn `autoBlink` off to drive the lids yourself.

The SDK plays one blend shape for each lid (`NpcifyBlendShapePlan`). A generated
face has `blink`, `blinkLeft`, `blinkRight`, `eyeBlinkLeft` and `eyeBlinkRight`,
and a VRoid face has `Fcl_EYE_Close` and its two sides. Before 0.9.0 all of them
played the blink, so each lid closed two or three times.

### Expressions of the VRM File

Since 0.10.0, with UniVRM 1.0 in the project, the SDK reads the preset expressions of the
model (`Vrm10Instance.Vrm.Expression`) and plays each expression with the blend
shapes that the VRM file binds to it, with the weights of the file, as the Web
SDK does. For a generated face, `happy` plays the joy shape of the face and
stops the blinks, and `ou` and `oh` play only their own shapes.

- An expression that the file binds does not play by alias names. Thus a bound
  `happy` does not play `mouthSmileLeft`, and a bound `aa` does not play
  `jawOpen`.
- An expression without binds keeps the alias names. The gaze of a generated
  face is an example: its eyes are bones, so `lookLeft` plays `eyeLookOutLeft`
  and `eyeLookInRight`.
- "Is binary" and the overrides of the blinks and of the gaze apply.
- A file with `blinkLeft` and `blinkRight` but without `blink` plays a blink on
  the two sides.
- Only the preset expressions play. Custom expressions of the file have no
  weight in the mixer.

A model without UniVRM plays by the alias names of its blend shapes. A game
with another VRM loader can give the expressions itself:
`NpcifyVrmExpressionSources.Register` takes a function from a
`SkinnedMeshRenderer` to a list of `NpcifyVrmExpression`.

## Example Project

[midaikidev/npcify-example-unity](https://github.com/midaikidev/npcify-example-unity)
is a third-person game with a baked offline NPC and an online NPC. It shows
runtime VRM loading with UniVRM, VRMA animations and an RPG dialogue UI.
<!-- public:end -->

## Internal documents

For the maintainers of this repository (not on the website):

- [Actor Protocol](../../docs/actor-protocol.md)
- [Streaming reply](../../docs/streaming_reply.md#engine-sdks)
- [ADR 0018: player session availability](../../docs/adr/0018-player-session-availability.md)
- [Voice input](../../docs/voice-input.md)
- [Real-time motion](../../docs/realtime-motion.md)
- [Performance protocol](../../docs/performance-protocol.md)
- [Sight](../../docs/sight.md)
- [Template-face playback](../../packages/vrm-renderer/README.md#template-face-playback)

## Running Tests

To run the standalone C# protocol, baked conversation, facial mixer, timeline player, and API client tests against the repository's golden NPCP compatibility fixtures:

```bash
docker run --rm -v "$(pwd):/workspace" -w /workspace/clients/unity-client/Tests~ mcr.microsoft.com/dotnet/sdk:8.0 dotnet run -- /workspace
```
