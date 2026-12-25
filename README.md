# Printer Chooser

Some applications print straight to the default printer without asking. Printer Chooser
adds a virtual printer that you make the default. Whenever something prints to it, a dialog
asks which real printer to use, along with copies, two-sided and color.

Written in C# with Avalonia, for Linux, macOS and Windows.

## Install

Build it (see below), put the output folder somewhere permanent, then run as your normal user:

```sh
printer-chooser install     # add the virtual printer, make it your default, start at login
printer-chooser             # start it right away
```

`install` asks for administrator rights if adding a printer needs them.
`printer-chooser uninstall` reverses it, and `printer-chooser list` shows the printers on offer.

While it runs there is a tray icon with a Quit entry (GNOME only shows it with an
AppIndicator extension). If it is not running, jobs wait in the print queue.

### For all users of a computer

On a terminal server, or any computer where several people are logged in at once, set it up as
a service instead:

```sh
printer-chooser install --service   # needs administrator rights
```

Everybody is then asked about their own print jobs only, from their next login on. This copies
the program to a folder that only administrators can change (`/usr/local/libexec/printer-chooser`,
`/Library/PrinterChooser` or `C:\Program Files\Printer Chooser`), so the original folder is no
longer needed. To update, run the same command from the new version. `printer-chooser uninstall`
removes it again for everyone, including jobs that are still waiting. Linux needs systemd.

- Jobs of users who are not logged in wait for up to 24 hours and are then deleted.
- If you are logged in more than once, the most recent session shows the dialog.
- If you had set your own default printer before, you may have to pick PrinterChooser yourself
  on Linux and macOS.

## Build

Needs the .NET 11 SDK. Publish on the system you are targeting to get a native (AOT) binary;
that also needs a C toolchain (clang, Xcode command line tools, or the Visual Studio C++ tools).

```sh
dotnet publish -c Release -r linux-x64 -o publish   # or osx-arm64, win-x64, ...
```

Publishing for a different operating system works too, but gives a larger self-contained
executable that is not AOT-compiled. Keep the libraries in the output folder next to the
executable; the `.dbg` and `.pdb` files are only for debugging.

Add `-p:Version=0.0.2` to give the build a version number. Without it, the .NET default of 1.0.0
is used. Releases get theirs from the tag.

## How it works

| | Virtual printer | Printing to the chosen printer |
|---|---|---|
| Linux, macOS | driverless IPP printer built into the app, added to CUPS | `lp` |
| Windows | built-in "Microsoft Print To PDF" driver on a local TCP port | PDFium and GDI |

No custom driver is involved. The app only listens on `127.0.0.1`, port 8639.

With `--service`, the listening part runs as a system service (systemd, launchd or a Windows
service), because services cannot show windows. An agent in every user's session gets that
user's jobs over a Unix socket or named pipe, shows the dialog and prints with the user's own
permissions. The operating system tells the service who each agent belongs to.

## Limitations

- On Windows, copies, two-sided and color set in the printing application are not passed on.
  Set them in the dialog.
- Options specific to one printer model, such as stapling, are not available.
- To the printing application, a job counts as printed once Printer Chooser has it, even if you
  then cancel the dialog.
- The port is shared by the whole computer. Without `--service`, if several people are logged
  in at once, only the first one's Printer Chooser runs, and it receives everyone's jobs.
- With `--service` on Windows, the print system reports user names without their domain. If a
  local and a domain account have the same name, neither is asked about jobs under that name.

## Test

The end-to-end tests run a private CUPS and X server in a container:

```sh
dotnet publish -c Release -r linux-x64 -o publish
docker build -t printer-chooser-test tests
mkdir -p /tmp/results
for part in flow ipp; do
  docker run --rm --init -v "$PWD/publish:/app:ro" -v "$PWD/tests:/t:ro" \
    -v /tmp/results:/out printer-chooser-test /t/e2e.sh $part
done
tests/run-service.sh publish /tmp/results/service   # runs systemd in the container
```

For Windows, use a disposable VM: publish for `win-x64`, copy the output into a folder named
`app` next to `tests/windows.ps1` and `tests/windows.cmd`, then run `windows.cmd` in the VM.
It installs a stand-in printer, tests install, printing, canceling and uninstall, and asks
for administrator rights six times. The stand-in printer "Chooser Test Target" is left behind.

For macOS, `tests/macos.sh <path to printer-chooser> <results folder>` does the same on a
disposable Mac where sudo needs no password.

GitHub Actions runs all of these on every push to `main` and on pull requests.

## Release

Push a tag such as `v0.0.1`. The release workflow builds and tests every platform with that
version number, then publishes the downloads with checksums as a GitHub release.

The downloads are not code-signed, so Windows and macOS warn when they are first opened.

## License

MIT, see [LICENSE](LICENSE). The licenses of the bundled libraries are in
[third-party-licenses](third-party-licenses).
