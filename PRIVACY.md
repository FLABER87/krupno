# Privacy policy

Krupno upscales your images on your own computer. It has no accounts, no analytics and no telemetry, and it never sends your images, their file names or its logs anywhere.

This policy covers Krupno (`Krupno.exe` and `krupno-cli.exe`) however it is installed: the installer, the portable ZIP, Scoop or WinGet. It applies from 14 December 2026; changes to it are visible in this file's history.

## What goes over the network

- **Update check.** When the window starts, it sends one request to github.com (`https://github.com/FLABER87/krupno/releases/latest`) to learn the number of the latest release. The request carries only Krupno's version, in its User-Agent. To turn it off, clear "Check for updates" in "Settings". The command-line tool doesn't check.
- **Downloads you ask for.** "Update" downloads the new installer and its checksums from github.com, and the installer downloads the models you pick from github.com.
- **Accelerators.** "Download" under the device list in "Settings", and `krupno-cli --install-accelerators`, ask Windows to download the GPU and NPU vendors' execution providers from Microsoft, under Microsoft's terms.
- **ONNX Runtime.** Krupno turns off the telemetry events of ONNX Runtime, the library that runs the models.

GitHub and Microsoft receive these requests like any other web request, with your IP address, under their own privacy statements. Nothing else goes over the network.

## What is stored on your computer

Everything below stays on your computer, in your Windows account's `%LOCALAPPDATA%\Krupno` unless noted. Krupno doesn't send any of it anywhere.

| What | Where | Why | How long |
|---|---|---|---|
| Settings | `settings.json` | Your choices between launches: model, scale, format, output folder, device, language, window position | Until you delete it |
| Logs of the window | `logs\krupno-*.log` | To find out what went wrong when something fails | The 20 newest; older ones are deleted automatically |
| Logs of updates | `logs\setup-*.log` | What Setup did when "Update" ran it | The 5 newest |
| Compiled models | `cache\compiled` | Accelerators' compiled models, so they aren't built again at every start | Up to 2 GB, the least recently used go first; removed on uninstall |
| Downloaded update | `updates` | The installer "Update" downloaded | Deleted at the next start |
| Your models | `models` | Models you add yourself | Until you delete them |
| Pasted images | `Pictures\Krupno` | An image pasted with Ctrl+V is saved there as a PNG, so it can be upscaled like a file | Until you delete them |

A log records, for each session of the window: the versions of Krupno, Windows, .NET, ONNX Runtime and DirectML; the computer's GPUs and their driver versions; for each run the model, device and settings, the full paths of the images and their results, warnings, and errors with their technical details (stack traces). Paths can include your Windows user name and folder and file names. The command-line tool keeps no log: it prints to the console.

Results go where you choose: next to the originals or into the output folder you pick.

## Uninstalling

Uninstalling removes Krupno and the compiled models. It leaves your settings, logs and models in `%LOCALAPPDATA%\Krupno` and your pasted images in `Pictures\Krupno`, so a reinstall keeps them. To remove all of it, delete those two folders. The portable ZIP uses the same folders; Scoop keeps the models folder until `scoop uninstall --purge krupno`.

## Sharing logs for support

Krupno never shares logs by itself. When a run fails, "Copy error details" puts a report of that run on the clipboard: the same facts as the log, and the log's path. You decide whether to share it or the log, for example in an issue on GitHub. Issues on GitHub are public, so look the text over first and remove any paths or names you don't want to show.

## Contact

Questions about this policy: [open an issue](https://github.com/FLABER87/krupno/issues).
