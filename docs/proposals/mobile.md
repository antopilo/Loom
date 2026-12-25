# Loom for iPhone plan

Status: in progress, working end to end in the simulator. `Mobile/Lokn.iOS` runs Loom's own modules client-only and compact (`LoknApplication.IsClientOnly`,
`IsCompact`) in a Goo phone shell (`PhoneShellView`): a first screen to pair a computer (Remote access: Nearby, a pasted link, or a `loom://`
link the Camera app opens), the host's sidebar, chats pushed full-screen with a back bar and an edge swipe, the shared Search palette and
Settings (`Core/SearchPalette.cs`, `Core/SettingsContent.cs`), the keyboard bridge (`GooView.TextInput.cs`), and a zoom of 1.2 so desktop sizes
read and touch well. A prompt typed on the phone runs on the paired computer and its reply streams back, and the Live Activity follows the chats
that run there (below). The app has Loom's icon (`Mobile/Lokn.iOS/Assets.xcassets`, drawn by `assets/brand/loom-ios.swift`, with dark and tinted
variants). Next: TestFlight (step 4).

Goal: a native iPhone app on TestFlight with the features of Tern's iPhone app, kept in step with Loom for Windows and Mac without
writing Loom's views a second time. The app is a client of the user's computers, as Tern's is: agents, terminals and files stay
on the computer, and the phone shows and drives them.

## Decisions

| Decision | Choice |
|---|---|
| Kind of app | A native iOS app, `net11.0-ios`, shipped through TestFlight. No web rendering: no web view draws any part of Loom. |
| The whole interface | Goo, in one full-screen view, as Tern draws its whole iPhone app with its desktop engine. The sidebar, navigation, settings, pairing, chats, the message box, menus and sheets are the desktop's own modules and panels at phone width, so styling and behavior cannot drift. |
| Native parts | Only what iOS owns: the keyboard connection (`UITextInput`), the share sheet, the photo picker and camera, haptics, push, the Live Activity and the notification service extension. They hold no logic and draw no Loom content. |
| Message box | Goo's text entry, connected to the keyboard by a `UITextInput` bridge in `Goo.iOS` that feeds Goo's composition contract (`PlatformInput.SetComposition`, `CommitText`, `FocusedEditorSnapshot`), as `Goo.Android`'s `GooInputConnection` does for Android keyboards. This is where Tern broke ([#270](https://github.com/stencil-hq/tern-sdk/issues/270), [#301](https://github.com/stencil-hq/tern-sdk/issues/301), [#400](https://github.com/stencil-hq/tern-sdk/issues/400)): the bridge ships with checks for Korean, Chinese (pinyin and stroke) and Japanese composition, dictation, autocorrect and the keyboard covering the box before the first TestFlight build. |
| Effects | `VisualEffects.IsNative` is true on iOS as on macOS. |
| Release | The iPhone app ships from the same commit and with the same version as Windows and Mac, from `release.yml`. |
| The web client (`Modules/Remote/Web`) | Frozen to security fixes once the app replaces it. |

## How Tern's iPhone app is made

Read from its TestFlight build (0.9.42), which also runs on Apple silicon Macs:

- One Rust executable of 176 MB: the desktop engine, cross-compiled. Swift is a few kilobytes, only to reach ActivityKit.
- One `UIView` with a `CAMetalLayer`, drawn by `wgpu`. No UIKit list, navigation or text view.
- Its own interface engine: an element tree styled by CSS (flex, grid, `@media` widths, transitions, custom `-stencil-*` properties).
- Phone layouts live inside each feature, beside the desktop one (`sqlite.phone_sheets`, `files_phone_acts`, `git.changes_sheets`).
- The message box is its own view implementing `UITextInput`, `UITextInteraction`, the loupe and Scribble.
- Native: `WKWebView` for browser panes, notifications, photos and camera (pairing QR codes), haptics, alerts.
- Two extensions: `TernActivity` (SwiftUI and WidgetKit, Live Activities) and `TernNotify` (notification service, for push).
- `Info.plist`: the `tern://` pairing scheme, iPhone and iPad, Apple silicon Macs and Vision Pro, 120 Hz, background push.

## Tern's iPhone features, and Loom's parts for them

| Tern on iPhone | Loom has | iPhone work |
|---|---|---|
| A client of one or more hosts | `LoknHosts`, `PairedHosts`, `RemoteClient` | Client-only mode: no This PC; reconnect when the app returns to the foreground or the network changes |
| Pairing, view only or control, LAN, Tailscale, relay | Pairing link, relay, Tailscale modes | The `loom://` URL scheme; a QR code scanned in the app or by the Camera app |
| Agent sessions: message box, model, questions, images | `ChatContent`, `RemoteChatSession` | The keyboard bridge; touch in place of hover |
| Terminals with a key row (Esc, Tab, Ctrl, Alt, arrows, Home, End, PgUp, PgDn) | `TerminalContent` over `pty.*` frames | The key row above the keyboard, kept while the message box is open too ([#277](https://github.com/stencil-hq/tern-sdk/issues/277)) |
| Browser blocks | Browser module (WebKit on macOS) | Open: left out of v1 unless decided otherwise |
| Plugin views, user plugins from the Files app | Built-in and source modules | v1: built-in modules only (no JIT on iOS; App Store rule 2.5.2) |
| One pane at a time, the palette to switch | `PanelWorkspace`, Search palette | The phone shell: one panel at a time, pushed and popped, swiping back from the edge |
| Live Activities | `ILiveActivity` (Core), `RunningChatsFeed` (Conversations) | Done while the app runs: one Live Activity for the chats that work or wait for the user, from a SwiftUI widget extension (below); updates while the app is suspended need APNs push |
| End-to-end encrypted push | Web push (RFC 8291) | APNs through Loom's account service; the payload encrypted for the device, decrypted by a notification service extension |
| iPad, Apple silicon Macs | Desktop layout | iPad uses the desktop layout at its width; the Mac build comes free with the iPad one |

Tern's own iPhone issues show what to avoid: its TestFlight build lagged its macOS release and missed omp's questions
([tern-sdk#257](https://github.com/stencil-hq/tern-sdk/issues/257)), composed Korean and Chinese input broke in its message box
([#270](https://github.com/stencil-hq/tern-sdk/issues/270), [#301](https://github.com/stencil-hq/tern-sdk/issues/301)), and its key row
disappears while the message box is open ([#277](https://github.com/stencil-hq/tern-sdk/issues/277)).

## The Live Activity

While chats of the paired computers work or wait for the user, the Lock Screen and the Dynamic Island show one Live Activity, as Tern's
`TernActivity` does: the chat's title (or `3 chats running` with the chat to open), its state (Working, Needs you, then Done), the time since
it started as a timer that counts by itself, the computer's name and Loom's mark, in Loom's colors. Tapping it opens the chat
(`lokn://conversations/open/<chat>@<host>`). When no chat runs any more it ends with Done, which stays on the Lock Screen four minutes.

- **Core:** `ILiveActivity` (`LoknApplication.LiveActivity`), `NoLiveActivity` by default; the iPhone app gives `IosLiveActivity`.
- **Conversations:** `RunningChatsFeed` follows every host's working chats and the chats whose agent asks something, which a paired host
  reports with its `waiting` set (`ConversationStore.AskingConversations`, so a chat no panel shows counts too), and sums them up. It exists only
  where `ILiveActivity.IsSupported`, so the desktop follows nothing for it.
- **Native:** `Mobile/LiveActivity` (an xcodegen project): `LoomLiveActivity.framework`, three C functions over ActivityKit that the app calls with
  the state as JSON, and the `LoomActivity` widget extension (`dev.lokn.ios.activity`) that draws it; both compile the shared
  `LoomActivityAttributes`. `scripts/ios.ps1` builds them with Xcode into `artifacts/ios/activity`, and the .NET build embeds the framework
  and the extension (`AdditionalAppExtensions`) and signs them. `Info.plist` sets `NSSupportsLiveActivities`.
- **In the background:** iOS suspends the app a few seconds after it leaves the screen, and a suspended app sends nothing: the timer keeps
  counting, but the state (Needs you, Done) changes only when the app runs again, and Done then counts to that moment. Updates while the app
  is suspended need ActivityKit's push updates through APNs, from Loom's account service as for notifications (step 4), which the free
  Personal Team cannot use.

## Parity rules

1. **One view per feature.** A panel adapts to the phone's width in its own module, beside its desktop layout, as Tern's features do; the
   phone never gets a copy of a view. Native code draws nothing of Loom's.
2. **A new kind of content works at phone width.** The chat checks build a fixture chat holding every kind (table, code, SVG, both
   Mermaid kinds, LaTeX, image, diff, cards, a form) at 390 px and at desktop width, and fail on overflow, clipped text or a missing image.
3. **Every action works by touch.** Hover-only actions and tips open on a tap or long press too, in the shared helper rather than per view.
4. **Modules never test the operating system.** Platform differences are Core services with a Windows, a macOS and an iOS part.

## Phone design rules

Loom for iPhone follows Apple's Human Interface Guidelines. Views read `LoknApplication.IsCompact` (or `ViewStyle.IsCompact`) and take their
sizes from `CompactMetrics` in Core, never from their own numbers, so every module agrees. On a phone Goo draws one of its units as
`CompactMetrics.Zoom` points (17/13), so the theme's 13-unit body text reads at 17 pt, iOS's body size; the sizes below are in points with
their Goo units.

| Rule | Size |
|---|---|
| Body text, list titles | 17 pt (13 units, the theme's font size) |
| Secondary lines, subtitles | 15 pt (`ViewStyle.SmallSize`, 12 units) |
| Anything a finger taps: rows, buttons, icon buttons, menu entries | at least 44 × 44 pt (`TouchTarget`, 34 units), even when the glyph is smaller |
| Side margins of screens and lists | 16 pt (`Margin`, 12 units), plus the safe area |
| Navigation bar | as iOS 26 draws it: 54 pt high, the title 17 pt semibold and centered, the back button a chevron in a round 44 pt button, with no label |
| The first screen's title | a large title, 34 pt bold (`LargeTitleSize`), as Mail, Messages and Settings start |
| Lists | full-width rows, one line of title with an optional secondary line, hairline separators inset to the text, no row backgrounds except the pressed one |
| Grouped content (settings, cards) | inset rounded groups, 10 pt corners (`GroupRadius`), with section headers in small muted capitals |

Behavior follows iOS too:

- **Nothing hovers.** Actions that show on hover on the desktop are in a long-press menu or always visible; tooltips never are the only label.
- **One thing per screen.** A panel fills the screen under the navigation bar; the sidebar is the first screen, not a column.
- **Primary actions where the thumb is.** New chat sits in the navigation bar's trailing corner as a compose button, Settings in its leading
  corner, and the message box stays at the bottom, above the keyboard.
- **The keyboard opens only for a field the user chose**, and the screen keeps the focused field above it.
- **Back** is the bar's leading chevron or a swipe from the left edge below the bar, never a close button. The swipe follows the finger and
  goes back once the panel is past a third of the screen, or at any distance when flicked; the screen under it darkens as a panel covers it.
- **Scrolling glides** after a flick and slows as UIKit's does, and a touch on a gliding list stops it without pressing what is under the
  finger.
- **Desktop ornaments** that make a phone screen busy (hover hints, shortcut labels, resize grips, decorative headers) are left out.

## Steps

1. **Goo on iOS (go or no-go).** `Goo.iOS` beside `Goo.Android`, proposed upstream to `obselate/goo`: a `UIView` that draws a Goo window
   through MoltenVK on Goo's `EmbeddedWindowHost`, driven by `CADisplayLink`, with touch scrolling, taps, long presses, text selection
   handles, the keyboard bridge and VoiceOver. Drawing, touch and trackpad scrolling already work in the simulator. It passes on a real
   iPhone when the fixture chat looks as on desktop, scrolls at 120 Hz, composes Korean and Chinese text correctly, and the transcript makes
   room when the keyboard opens. If it fails, Goo is fixed; there is no web fallback.
2. **The phone shell.** The app hosts Loom's modules from a fixed list (no folder scan, reloads, Hotload, Community or module updates on
   iOS), in client-only mode: no `Hosts.Local`; `OmpService` and `LocalWorkspaceHost` never start a process. A phone shell takes the place
   of the docking workspace: one panel at a time, a back gesture, sheets for menus and the palette, safe areas and the keyboard's inset.
3. **Shared code the phone needs.**
   - The chat list model (`ChatList`), computed once for the desktop sidebar and the phone. Then its actions (pin, rename, archive, delete, new chat).
   - Images referenced by path read through the panel's `IWorkspaceHost`, not this machine's disk: `MarkdownView.FindImageSource`,
     `MediaCard.ReadSize`, `ChatContent.Forms`, `ChatContent.Connectors`. `IMarkdownRenderer.Build` takes the host, a Core change that
     ships with an app release.
   - Hover-only actions and tips (`HoverActions`, `ChatContent.CompactDialogs`, `TranscriptMarks`, `EffortTip`, `ContextMeter`) open on
     a tap or long press too.
   - Phone-width layouts of the sidebar and the chat, in their modules.
4. **First internal TestFlight build: chats.** The sidebar and chats of a paired computer, pairing through `loom://` and a QR code, the
   message box with the key row, attachments from Photos and Files, and APNs push with the notification service extension.
5. **The rest of Tern's features.** Terminal with the key row, Files, Editor and Git; Live Activities (done while the app runs; push updates
   with step 4's APNs); iPad.
6. **Release in step.** `scripts/ios.ps1` builds, signs and uploads; `release.yml` runs it with the desktop jobs. Before a release, CI runs
   the current host against the last released iPhone app, so a TestFlight build that lags still works.

## Testing locally

Everything before TestFlight runs without the paid Apple Developer Program:

- **Simulator.** Xcode alone, signed in with any Apple ID or none; simulator builds are not signed. The simulator shares the Mac's
  network, so the app pairs with a bare Loom on the same Mac (`Loom --bare <folder>`, its daemon on `localhost`) and the whole loop
  (pairing, chats, terminals, files) runs on one machine. Goo draws there with the Goo fork's `ios-draws` changes (no non-zero base
  instance, which the simulator's Metal device lacks), but slowly: the simulator's GPU takes about 260 ms per frame of a chat at 3×
  (MoltenVK's "Execute a MTLCommandBuffer on GPU"), so Goo screens scroll at 5 to 7 frames per second, and about 25 at 1×. The simulator
  checks layout and behavior; smoothness is checked on an iPhone.
- **Your own iPhone.** Xcode's free Personal Team (Settings › Accounts, an ordinary Apple ID) signs a development build for a phone
  connected to the Mac, with Developer Mode on: `pwsh scripts/ios.ps1 -Device` builds Release for it, has Xcode create or renew the
  certificate and the `dev.lokn.ios` profile through the small project in `Mobile/Signing`, installs and launches it. The first launch
  needs Settings › General › VPN & Device Management › Trust on the phone. The same build makes the Live Activity's `dev.lokn.ios.activity`
  profile, which `ios.ps1` puts inside the extension with the entitlements it grants, so the .NET build signs the extension with it. Such a build stops opening after 7 days until it is run again,
  and cannot use push notifications; everything else works. iOS refuses to launch an app on a locked phone, so measuring on it needs
  Auto-Lock off.
- **Smoothness on an iPhone.** Measured on an iPhone 15 Plus (60 Hz, 3×) with `GOO_FRAME_PROFILE=1`, MoltenVK's
  `MVK_CONFIG_PERFORMANCE_TRACKING=1` and Instruments' Metal System Trace (`xcrun xctrace record --template 'Metal System Trace'`, after
  `xcrun devicectl device info details` so Instruments sees the phone). What made scrolling lag, and what fixed it:
  - The sidebar drew under every shown panel; the shell no longer draws it under a settled one (Settings: 40% of frames shown → 90 to 97%).
  - A view whose fields Goo cannot track, as `PanelSurface` is, rebuilds after every callback on its elements, so any handler a touch
    reaches rebuilt the whole chat (3 to 19 ms) as each scroll began. On a phone the chat no longer attaches the desktop's middle-button
    and right-click handlers, Markdown links open on release alone (a touch that becomes a scroll is canceled, never released), and the
    Goo fork rebuilds after a gesture notification only when it reaches application code (`GestureSession.Delivers`), so a long press
    canceled by a scroll costs nothing. Leaving or reaching the end of a transcript no longer rebuilds the chat either
    (`TranscriptFollow.IsFollowingNow`, the Latest button in its own cell).
  - Rounded clipping draws into a layer and splits the frame's render pass; the context meter's bar no longer clips its fill.
  - Goo redraws only what changed since a swapchain image last showed, but CAMetalLayer hands out drawables that keep no contents, so on a
    phone the navigation bar over a scrolling chat flickered with stale pixels. Goo renders into a persistent image there, as on macOS.
  - Opening a chat for the first time costs Goo two display frames or more on the GPU for its first frames, so a slide Goo drew itself ran at
    30 frames per second (a chat already shown: 12 ms per frame, 60). Pushes and pops are Core Animation's now (`PhoneStage`): Goo draws the
    new screen at rest, the screen left behind is a render-server snapshot, and the render server moves both. Only a swipe back, whose screens
    are both drawn already, is Goo's own motion.
  - GPU time per frame is not a cost measure there: iOS lowers the GPU's clock until a frame's work fills most of the 16.7 ms, so a chat
    read about 13 ms with any one kind of draw skipped, and about 1 ms with all of them. A lower render scale while scrolling flashed at
    each switch (each recreates the swapchain), and a lower scale at rest blurs text, so Loom draws at the screen's scale.
- **Fixture chats.** The Goo test (step 1) first draws a fixture transcript holding every kind of content, with no host at all.

## Needs

For local testing:

- Xcode, full, on the Mac that builds the app (the command line tools are not enough), and the .NET `ios` workload of the SDK that builds it.

For TestFlight and push, later:

- An Apple Developer Program team, the bundle ID (`dev.lokn.ios`), an App Store Connect app record, an Apple Distribution certificate,
  and an App Store Connect API key in the CI secrets.
- The export compliance answer for the secure channel's ECDH and AES-GCM in `Info.plist`.
- Swift and Xcode in CI for the Live Activity extension, which only SwiftUI can draw.

## Open

- Browser pages on iOS (a WKWebView inside the Browser panel), or none in v1.
- Modules beyond the built-in ones on iOS: later, if at all.
