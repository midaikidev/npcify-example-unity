# Npcify Unity example

A small third-person game made with Unity 6. Two AI characters made with
[Npcify](https://npcify.ai) stand in the level:

| NPC | Mode | Where the replies come from |
| --- | --- | --- |
| **ひなた (offline)** | Offline, baked | A baked conversation that ships with the game (`.npcp` file). No network. |
| **Vespera** | Online | The Npcify API generates each reply, voice and animation at run time. |

Walk to an NPC, press **E** and talk. The dialogue box works like a classic RPG:
typewriter text with voice and lip-sync, numbered reply choices, and (for the
online NPC) a free-text reply or your own voice.

![The level at the start](Docs/01-scene.jpg)

| Offline NPC | Online NPC |
| --- | --- |
| ![Offline NPC](Docs/04-offline-choices.jpg) | ![Online NPC](Docs/09-online-reply.jpg) |

## Requirements

- Unity **6000.2.9f1** (Unity 6.2). Other Unity 6 versions probably work.
- macOS or Windows.
- An internet connection when you open the project for the first time
  (Unity downloads UniVRM from GitHub) and for the online NPC.

## Start

1. Clone the repository.
2. Copy `.env.example` to `.env` and set `NPCIFY_API_KEY` to your Npcify API key.
   Create the key in the Npcify dashboard (**Settings > API keys**) and give it
   access to both characters. The offline NPC works without a key.
3. Open the project folder in Unity Hub. The scene
   `Assets/NpcifyDemo/Scenes/NpcifyDemo.unity` opens.
4. Press **Play**.

The `.env` file is in `.gitignore`. Do not commit your key.

## Controls

| Action | Keyboard and mouse |
| --- | --- |
| Move, look, sprint, jump | WASD, mouse, Shift, Space (a gamepad also works) |
| Talk to the nearby NPC | **E**, left click, or the west button of a gamepad |
| Choose a reply | **1**–**9** or click |
| Skip the current line | Space or click the dialogue box |
| Type your own reply (online NPC) | Tab, then Enter |
| Speak your own reply (online NPC) | Hold **V** while you speak |
| Leave the conversation | Esc or **×** |

## How it works

| Part | File |
| --- | --- |
| Player | The Starter Assets third-person character (`PlayerRobot`) of Unity's *Get Started* template, with an over-the-shoulder Cinemachine camera |
| Settings from `.env` | `Assets/NpcifyDemo/Scripts/DemoEnv.cs` |
| NPC: loads the VRM model with UniVRM, plays VRMA animations, adds `NpcifyCharacter` | `Assets/NpcifyDemo/Scripts/NpcifyNpc.cs`, `NpcVrmaPlayer.cs` |
| Model, animations and conversation sources (offline folder or API) | `Assets/NpcifyDemo/Scripts/NpcCharacterSource.cs` |
| Interaction prompt, conversation flow and input | `Assets/NpcifyDemo/Scripts/NpcDialogueController.cs` |
| RPG dialogue UI (built in code) | `Assets/NpcifyDemo/Scripts/DialogueView.cs` |
| Over-the-shoulder conversation camera | `Assets/NpcifyDemo/Scripts/DialogueCameraRig.cs` |
| Anime look: toon shader, ink lines, renderer setup | `Assets/NpcifyDemo/Rendering/`, `Assets/NpcifyDemo/Editor/ToonStyleBuilder.cs` |

`NpcifyCharacter` from the Npcify Unity SDK does the character work: it plays
each staging (speech audio, lip-sync visemes, expressions, animation cues,
typewriter text) and writes the face blend shapes of the VRM model.

- **Offline NPC.** The game reads `Assets/StreamingAssets/Npcify/hinata/`:
  the VRM model, its VRMA animations and the baked conversation
  (`conversation.npcp`). `NpcifyCharacter.AttachBakedConversation()` loads the
  conversation; every choice plays the recorded reply from memory.
- **Online NPC.** The game downloads the VRM model and the animations through
  the API, then `CreateConversationAsync()` and `ReplyAsync()` request each
  reply from the API.
- **Voice input.** When the owner of the online character turns voice input on
  in its STT tab, the player can hold **V** and speak while the reply choices
  show. The game calls `StartListening` at the press and `StopListeningAsync`
  at the release. The SDK streams the microphone to the server while the player
  speaks, so the text comes soon after the release, and the game sends it like a
  typed reply. A press shorter than 0.3 s sends nothing. The owner pays each
  recognition. The operating system can ask for the microphone at the first
  press.
- **Live motion.** When the owner of the online character turns **Live
  motion** on, the server generates the body motion of each reply and the SDK
  plays it over the idle VRMA on the UniVRM control rig. The game calls
  `PrepareLiveMotionAsync()` when the player opens the conversation with the
  talk key and when the reply field gets focus, so that the first reply does
  not wait for the GPU. A character without live motion plays its animation
  clips.
- **Sight.** When the owner of the online character turns **sight** on in its
  Sight tab, the NPC sees the game: after the conversation starts, the game
  calls `StartSight` with the main camera, and the SDK sends a frame of the
  screen every 5 s and when the picture changes. The character reads what it
  saw in its next reply. The owner pays each frame. The end of the
  conversation stops sight.

The Npcify Unity SDK is in `Packages/ai.npcify.sdk` (version 0.13.0).

### Anime look

The level is drawn in a cel-shaded anime style:

- **Cel shading.** The level and the player use `NpcifyDemo/Toon Lit`
  (`Assets/NpcifyDemo/Rendering/NpcifyToonLit.shader`): two flat tones (lit and a
  tinted shade), hard shadow shapes, and a thin rim light. The VRM characters keep
  their own MToon materials.
- **Ink lines.** A URP *Full Screen Pass* renderer feature runs
  `NpcifyDemo/Ink Outline` (`NpcifyInkOutline.shader`). Depth and normal edges
  darken the color below them, so the lines have the color of the surface. They
  fade out with distance. On the VRM characters only depth edges make lines (the
  silhouette and overlaps), so hair strands and faces stay clean: the characters are
  on the `NpcifyCharacter` layer, and the *Npcify Character Stencil* feature marks
  them with stencil 1 for the second ink pass. The *MToon Outline* feature draws the
  outlines that a VRM material sets.
- **Color.** A global volume (`Assets/NpcifyDemo/Rendering/ToonVolume.asset`)
  adds saturation and a soft bloom. Ambient occlusion is off.

`ToonStyleBuilder` (in the **Npcify > Rebuild Demo Scene** step) makes the toon
materials from the template materials and adds the renderer features. To change
the look, edit the shader properties, then rebuild the scene.

## Use your own characters

1. Change the character IDs in `.env`:
   - `NPCIFY_ONLINE_CHARACTER_ID`: any character that your key can access.
   - `NPCIFY_OFFLINE_CHARACTER_ID`: a character with **Enable baked conversation**
     turned on (dashboard: character editor, **Baking** tab).
2. Run **Npcify > Download Offline Character** in the Unity menu. It replaces
   the files in `Assets/StreamingAssets/Npcify/hinata/`.

## Builds

**Npcify > Build > macOS** or **Windows** makes a player in `Builds/`. The build
script copies your `.env` next to the game, so the online NPC works in the
build. Do not share a build that contains your key; give each player their own
key or call the API from your own server.

## Smoke test

The game has a scripted test that walks to each NPC, talks for two turns,
saves screenshots and quits with exit code 0 when everything worked:

```bash
"Builds/macOS/NpcifyUnityDemo.app/Contents/MacOS/Npcify Unity Demo" -npcifyAutotest /tmp/npcify-shots -logFile /tmp/npcify.log
```

`-npcifyAutotestReply "Please wave at me."` types that reply to the online
NPC in place of the first choice. For a character with live motion on, the
log reports the live frames of the reply (when they arrived, how many played,
the first frame's time on the staging clock, how high each hand went), and
the test fails when no frame played.

## Licenses

- The demo code (`Assets/NpcifyDemo`) is MIT licensed, see [LICENSE](LICENSE).
- The level, the player character and the other assets from Unity's
  *Get Started* template (`Assets/SourceFiles`, `Assets/Prefabs`, `Assets/Materials`,
  `Assets/Scenes`, …) are under the
  [Unity Companion License](https://unity.com/legal/licenses/unity-companion-license).
- [UniVRM](https://github.com/vrm-c/UniVRM) is MIT licensed.
- The two characters (models, voices, conversation) belong to Npcify and are
  included for this demo only.
