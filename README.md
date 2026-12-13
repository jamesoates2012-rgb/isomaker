# ISO Creator

A tiny Windows app for making ISO files. Drag in files and folders, type a name, click **Create ISO**, and the `.iso` lands on your Desktop.

## Features

- Drag and drop any mix of files and folders
- The name you type becomes both the file name and the disc's volume label
- Saves to your Desktop and never overwrites: `Name.iso`, `Name (1).iso`, …
- Progress bar and a Cancel button; a half-written ISO is cleaned up
- No size limit; files of 4 GB or more are supported (the ISO is made as UDF only in that case)
- Uses IMAPI2, the disc-image engine built into Windows, so there are no extra dependencies

## Using it

1. Run `ISOCreator.exe`.
2. Drag files and folders into the window. Select items and press **Delete** (or **Remove**) to take them out.
3. Type a name, or keep the one filled in from the first item.
4. Click **Create ISO** (or press Enter).

Drag and drop doesn't work if the app is run as administrator (a Windows restriction), so run it normally.

## Building

Requires Windows and the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

The exe is written to `publish\ISOCreator.exe`. Add `--self-contained true` to make one that runs on PCs without .NET installed (larger file).

## Project layout

| File | What it does |
| --- | --- |
| `MainForm.cs` | The window: drop list, name box, progress, buttons |
| `IsoBuilder.cs` | Builds the ISO with IMAPI2 |
| `Program.cs` | Entry point |
