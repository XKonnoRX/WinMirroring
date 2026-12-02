/** Everything the settings page shows, as the app hands it over. */

export type SettingsState = {
  device: { name: string; id: string; fingerprint: string; fingerprintFull: string; network: string; version: string; versionText: string; status: string }
  input: {
    enabled: boolean
    edgeResistance: number
    smoothing: boolean
    maxSmoothingDelay: number
    syncKeyboardLayout: boolean
    smoothingText: string
    adminControl: boolean
    adminControlText: string
    /** The helper exe ships with this build. */
    adminHelper: boolean
    /** A scheduled task is registered, so the helper starts without a prompt. */
    adminNoPrompt: boolean
    elevationText: string
    canRestartElevated: boolean
  }
  clipboard: { enabled: boolean; shareFiles: boolean; dragDrop: boolean; maxInline: number; directPaste: number; activity: string }
  audio: {
    send: boolean
    followInput: boolean
    pinnedId: string
    muteLocal: boolean
    receive: boolean
    bitrate: number
    buffer: number
    status: string
    targets: { id: string; name: string }[]
    /** Other devices may send their microphone here. */
    acceptMic: boolean
    /** Id of the output it is played into; empty for "find a virtual cable". */
    micOutput: string
    micOutputs: { id: string; name: string }[]
    /** Where it would go right now, or what is missing. */
    micNote: string
  }
  screen: {
    allowViewing: boolean
    allowControl: boolean
    windowDrag: boolean
    hideSentWindow: boolean
    autoKeyboard: boolean
    keyboardButton: boolean
    directPresent: boolean
    pageGrips: boolean
    threeFingerSwipe: boolean
    showStats: boolean
    dictationButton: boolean
    sharpStill: boolean
    closeUnusedMinutes: number
    maxFps: number
    quality: number
    codec: string
    codecs: { value: string; label: string }[]
    videoBitrate: number
    virtualDisplay: string
    virtualDisplayInstalled: boolean
    sources: { streamId: number; title: string; peer: string }[]
  }
  shell: { allowCommands: boolean; allowElevatedCommands: boolean }
  power: {
    saving: string
    fps: number
    savingNow: boolean
    onBattery: boolean
    options: { value: string; label: string }[]
  }
  network: {
    discoveryPort: number
    transportPort: number
    interfaces: { id: string; name: string; address: string; details: string; selected: boolean; vpn: boolean }[]
    addresses: string[]
  }
  startup: { withWindows: boolean; autoUpdate: boolean; quietMode: boolean }
  health: { name: string; ok: boolean; detail: string }[]
}
