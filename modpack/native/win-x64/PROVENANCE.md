# WebRTC Native Runtime Provenance

`datachannel.dll` is the unmodified Windows x64 binary from
`libdatachannel` v0.25.0:

- release asset: `libdatachannel-v0.25.0-windows-x64.zip`
- asset SHA-256: `9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52`
- extracted DLL SHA-256: `2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc`
- license: MPL-2.0, copied under `modpack/licenses/libdatachannel/`

`msvcp140.dll`, `vcruntime140.dll`, and `vcruntime140_1.dll` are unmodified
app-local components from Microsoft VC++ Redistributable x64 version
14.44.35211.0. They were extracted from an Authenticode-valid Microsoft
`VC_redist.x64.exe` and are covered by
`modpack/licenses/microsoft-vc-runtime/NOTICE.txt`.

`SHA256SUMS.txt` is enforced by both `build_release.py` and the in-game
updater. The client loads these files only from
`IFZ.ModPack/native/win-x64`; they are never added to
`ScriptingAssemblies.json`.
