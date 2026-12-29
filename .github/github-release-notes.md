## Proactiview 5.3.4 build 7

### Conversation controls

- Improved spoken commands in Gemini Live Duplex. Say “End conversation” or “Take a photo”. On Android and iOS, you can also say “Turn on the flashlight” or “Turn off the flashlight”.
- On Android, the live transcript button now comes before More conversation controls. In Settings, you can add microphone, camera, camera switching, live transcript and end conversation to the menu and screen reader actions. Existing choices stay in place.
- Shake to pause. The assistant finishes its current reply, then stays quiet until you shake again. The microphone, camera, screen sharing and lights pause immediately.
- Improved camera frame timing for Gemini Live Duplex on Android.

### Earlier changes in 5.3.4

### WebRTC and Ray-Ban Meta glasses

- Gemini Live Duplex on iPhone now uses WebRTC to reduce audio delay. Thanks to [Guliwer777](https://github.com/Guliwer777) for implementing [WebRTC](https://github.com/paoscripts/Proactiview/pull/48) and [Ray-Ban Meta camera support](https://github.com/paoscripts/Proactiview/pull/49) on iOS.
- The glasses camera is also available on Android 10 and later. Pair the glasses in Meta AI, then open Settings in Proactiview to connect and grant camera access. The Meta beta requires a separate invitation. The app can switch back to the phone camera in the foreground if you have granted permission.

### Conversations

- Start a conversation without saving it to history. On Android, hold Start conversation or use its TalkBack action. On iPhone and iPad, use the button’s context menu or VoiceOver action. On Mac, use the context menu. On Windows, press Shift+F10 on the button.
- The choice applies to that conversation, including reconnects, model changes and recovery from a failed switch. The conversation stays out of history and history backups. Starting a regular conversation still saves it. Model requests and local technical diagnostics continue to work.
- The first item in a call identifies the active model and updates when you change models. Screen readers can read it, and on Windows it is reachable with Tab.
- On Android, iPhone and iPad, one camera control replaces two choices. Its label names the camera you will switch to. On iPhone and iPad, the app ignores repeated switches while a change is in progress.

### Reporting problems and privacy

- In Help and contact, choose Report a problem. On all platforms, including macOS and Windows, enter a description and choose whether to include technical logs. The description field receives focus, and the mail button becomes available after you enter text. If preparation fails, you can retry without retyping the description.
- Turning off logs also omits the settings summary. The choice applies to one report. If you include logs, Android, macOS and Windows attach a text file. On iPhone and iPad, short reports go in the email body and longer ones use the share sheet. You decide whether to send the message.
- Local logs cover up to 24 hours and take up to 1 MB. Dates appear once per UTC day. Times use whole seconds, including in older entries, while timing measurements retain their precision.
- Reports show selected settings and events for models, the microphone, cameras, audio playback, voice previews and errors. They distinguish saved echo protection preferences from the active call setting and actual microphone blocking, including differences between audio paths. Logs exclude API keys, conversation content, photos and recordings.
- Updated the Android and Apple privacy information to cover OpenAI, local diagnostics and voluntary reports. Updated links to privacy and data deletion information.

### Navigation and platform fixes

- Help and contact shows the installed version, build number, contributors and their roles. Updated translations and made What’s new easier to navigate by paragraph with TalkBack.
- Android now follows the Apple tab order: Home, Conversation history, Help and contact, Settings. Favorites and captured images remain on Home.
- Apple improvements in this series include clearer VoiceOver navigation, a distinct selection indicator, better fitting tab labels and renaming conversations after using Duplex. The app clears the conversation and search context when a call ends. On macOS, reopening the app restores its window.
- Windows now detects newer builds of the same version.
