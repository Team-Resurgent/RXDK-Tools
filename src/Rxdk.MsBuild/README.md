# RXDK MSBuild Integration (experimental)

This is an attempt to bring the experience of using RXDK with Visual Studio up to the same level as
official console SDKs offer. I wrote up some [notes](NOTES.md) about how it works.

It's currently experimental, but it's able to build a proper XBE.

## Usage

For now, this isn't included in the VSIX. To use it, copy the `RXDK` folder to here:
```
C:\Program Files\Microsoft Visual Studio\<your VS version>\Enterprise\MSBuild\Microsoft\VC\v170\Application Type
```

It needs the RXDK SDK and the RXDK LLVM toolchain (clang/lld), which the RXDK tool window's
Complete Setup installs under `C:\ProgramData\RXDK` (`sdk\` and `llvm\xbox-windows-x64\`).
With that layout no environment variables are needed; these are optional overrides:
- `RXDK` to the RXDK install root, if it isn't `C:\ProgramData\RXDK` (without it, the standalone
  installer's recorded path `HKLM\SOFTWARE\TeamResurgent\RXDK\InstallPath` is tried, then
  `%ProgramData%\RXDK`)
- `RXDK_LLVM` to the root of an unpacked `xbox-<os>-<arch>` LLVM toolchain (the folder holding
  `bin\clang.exe`), to use it instead of the managed install under `%RXDK%\llvm` (or
  `%ProgramData%\RXDK\llvm` when `RXDK` is unset)

Here are some notes if you're planning to work on it:
- Any modifications to the files won't be picked up by Visual Studio until you restart it
- Unless you're working on property pages, using MSBuild from the command line lets you iterate faster
- Symlinking the `RXDK` folder into `Application Types` is super handy
