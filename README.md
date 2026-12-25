# MoonCAD for AutoCAD

[English](README.md) · [Русский](README.ru.md)

MoonCAD is a Windows x64 AutoCAD add-in for **as-built façade drawings and measured floor plans from LiDAR and SLAM point clouds**. Work from RCP or RCS scans in model space and trace the resulting views as ordinary DWG geometry.

[Build from source](#build-from-source) · [MIT License](LICENSE)

## Install on AutoCAD 2025

| | |
| --- | --- |
| **[↓ Download the latest MoonCAD installer](https://github.com/myym00n/MoonCAD/releases/latest/download/MoonCAD-Setup.exe)** | [Release notes and SHA-256](https://github.com/myym00n/MoonCAD/releases/latest) |
| **[↓ Download the PowerShell ZIP without an EXE](https://github.com/myym00n/MoonCAD/releases/latest/download/MoonCAD-Install-PowerShell.zip)** | [Installer source code](installer/) |
| **Requires** | Full Autodesk AutoCAD 2025 for Windows x64 |

1. Close AutoCAD and run `MoonCAD-Setup.exe`.
2. Click **Install / Установить** and approve the Windows administrator prompt. Setup copies the embedded add-in and registers it for AutoCAD 2025.
3. Open a drawing in AutoCAD. The **MoonCAD** ribbon appears automatically. Enter `FPRIBBON` if you need to open it again.
4. To choose the language, open **MoonCAD → Tools → Language / Язык** or enter `FPLANGUAGE`. Select **English** or **Русский**, then restart AutoCAD. MoonCAD remembers your choice. Its command names are identical in both languages.

The public preview installer is unsigned. Its release includes a SHA-256 checksum. In PowerShell, `Get-FileHash .\MoonCAD-Setup.exe -Algorithm SHA256` gives the value to compare. For updates, use **MoonCAD → Updates** (`FPUPDATES`). Reopen the installer and choose **Disable / Отключить** to turn off autoload.

### Install without an EXE

The ZIP contains `Install.ps1` and `FacadePanels.dll`. The DLL is the same compiled add-in included in the EXE installer. See the [PowerShell installer](installer/Install.ps1) and [EXE installer](installer/MoonCadSetup.cs) sources.

1. Download the ZIP. Run `Get-FileHash .\MoonCAD-Install-PowerShell.zip -Algorithm SHA256` and compare the result with the ZIP checksum in the [release notes](https://github.com/myym00n/MoonCAD/releases/latest).
2. Extract both files into one folder and close AutoCAD. Open PowerShell as administrator and change to that folder.
3. Run `.\Install.ps1`. The script copies the DLL to the Autodesk folder under Program Files and registers MoonCAD autoload for AutoCAD 2025 in the local Windows registry. The script makes no network requests.

Run `.\Install.ps1 -Disable` with AutoCAD closed to remove the autoload registration. If PowerShell blocks the downloaded script under the RemoteSigned policy, review the script and verify the checksum before unblocking that file individually. [Microsoft’s guidance on Unblock-File](https://learn.microsoft.com/powershell/module/microsoft.powershell.utility/unblock-file)

### Preview builds for AutoCAD 2020–2024

The [MoonCAD 1.2.18 preview release](https://github.com/myym00n/MoonCAD/releases/tag/v1.2.18-preview) has unsigned **unstable installers** for full AutoCAD **2020** and **2022** on Windows x64. Close AutoCAD, run the EXE for your year and click **Install**. Reopen AutoCAD and a drawing to load the MoonCAD ribbon automatically. **Disable** in the same installer turns off autoload for that year.

The preview release also has ZIPs for AutoCAD 2020, 2021, and 2022–2024. For a manual load, extract the appropriate ZIP to a trusted folder, run `NETLOAD` and select `FacadePanels.dll`, then run `FPRIBBON`. Repeat `NETLOAD` in a new AutoCAD session.

## Build from source

The [plug-in source](src/FacadePanels/) builds version 1.2.18. Select the Autodesk SDK or installation libraries that match the build target.

| AutoCAD | `AutoCADYear` | Target framework | Build output under `src/FacadePanels/bin/Release/` |
| --- | --- | --- | --- |
| 2020 | 2020 | .NET Framework 4.7 | `AutoCAD2020/net47/` |
| 2021 | 2021 | .NET Framework 4.8 | `AutoCAD2021/net48/` |
| 2022–2024 | 2022 | .NET Framework 4.8 | `AutoCAD2022/net48/` |
| 2025 | 2025 (default) | .NET 8 | `net8.0-windows/` |

Autodesk lists the 2022 managed SDK as compatible with AutoCAD 2023 and 2024. The legacy builds are compiled against the corresponding SDKs. Runtime testing in those AutoCAD versions is pending. [Autodesk compatibility table](https://help.autodesk.com/cloudhelp/2024/ENU/AutoCAD-Customization/files/GUID-A6C680F2-DE2E-418A-A182-E4884073338A.htm)

1. Click **Fork** on GitHub if you want to maintain your own copy. Clone your fork or download the source using **Code → Download ZIP**.
2. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) for Windows x64. Use the AutoCAD installation folder or the `inc` folder of the matching [ObjectARX SDK](https://aps.autodesk.com/developer/overview/objectarx-autocad-sdk). Legacy builds restore the Microsoft .NET Framework reference assemblies from NuGet.
3. Open PowerShell in the repository folder and select your build target.

   ```powershell
   dotnet build .\src\FacadePanels\FacadePanels.csproj -c Release
   ```

   For example, build for AutoCAD 2022 from a local ObjectARX SDK folder.

   ```powershell
   dotnet build .\src\FacadePanels\FacadePanels.csproj -c Release -p:AutoCADYear=2022 '-p:AutoCADDirectory=D:\ObjectARX2022\inc'
   ```

4. The output folder in the table contains `FacadePanels.dll` and a copy of `LICENSE`. In AutoCAD, open a drawing and use `NETLOAD` to select the built DLL from a trusted location, then run `FPRIBBON`. If another MoonCAD version loads automatically, disable its autoload and restart AutoCAD before loading the test build.

To rebuild a preview EXE, open PowerShell 7 and pass the matching DLL to the [setup build script](installer/Build-PreviewSetup.ps1). The script uses the Windows .NET Framework compiler.

```powershell
.\installer\Build-PreviewSetup.ps1 -AutoCADYear 2022 -Payload .\src\FacadePanels\bin\Release\AutoCAD2022\net48\FacadePanels.dll
```

### License and credit

The [MIT License](LICENSE) permits forks, modification, redistribution and commercial use. Keep the license and its copyright notice with every distributed copy or substantial portion, including binary redistributions. The notice credits **myym00n** and links to the original MoonCAD repository. Autodesk libraries are separate dependencies and are supplied by your Autodesk installation.

## What you can do

| Workflow | Commands and tools |
| --- | --- |
| **Point-cloud drafting** | Attach Autodesk ReCap RCP/RCS, change RGB, intensity or height coloring, adjust point size and transparency, crop scan data and orbit around a picked point. Intensity requires an intensity channel in the scan. |
| **Façade elevations and unfolding** | Draw or select a footprint on a top view and create orthographic front views of straight walls. Use rectangular or polygonal depth zones to include features such as steps, roof eaves and entrance canopies. Change the spacing between views and open a numbered façade map. |
| **Sections and construction lines** | Make horizontal and vertical sections within a selected area, or define the cutting plane by a line. Link sections to the main façade for orthogonal transfer. Show multiple sections or isolated fragments, then switch to one viewport while keeping them in the DWG. |
| **Measured plans and Scan-to-CAD** | Create slices by elevation, trace rooms and openings, fit wall lines from an uncompressed LAS, and draw doors, windows and stairs. |

### First façade drawing

1. Choose **Cloud → Attach cloud** on the MoonCAD ribbon and pick your RCP/RCS. Check a known distance before drafting.
2. Choose **Unfold → From footprint** (`FPUNFOLD`). Draw or select a 2D footprint, then choose a uniform depth or draw the areas to include.
3. Use **Sections → Section in area** (`FPSECTIONAREA`) to create a section within a selected area. Use a vertical construction line to transfer width from a top view and a horizontal line to transfer height from a side view.

MoonCAD projects clouds for straight walls. Curved footprint segments can appear in the façade map and layout by arc length. Cylindrical point-cloud unfolding is a future feature. Check the first public build on a copy of your DWG.

## FARO and as-built workflows

If you are looking for a **FARO As-Built for AutoCAD alternative for façade tracing**, MoonCAD covers a focused Scan-to-CAD workflow including RCP/RCS drafting, façade elevations, point-cloud sections and floor plans. A scan from FARO SCENE or another registration package can be used after indexing or exporting it as a supported RCP/RCS. An uncompressed LAS is used separately for wall fitting. [FARO As-Built for AutoCAD](https://knowledge.faro.com/Software/As-Built/As-Built_for_AutoCAD_Software) and Autodesk AutoCAD are products of their respective owners. MoonCAD is independently developed.

## Work with me

MoonCAD is in active development. To collaborate on the project, report a bug or suggest a feature, [open a GitHub issue](https://github.com/myym00n/MoonCAD/issues/new).

## Buy me a coffee

If MoonCAD helped with your survey or drafting work, you can buy me a coffee once the support links are added here. The project already has a [funding configuration](.github/FUNDING.yml) ready for those links.
