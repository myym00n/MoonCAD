# MoonCAD for AutoCAD 2025

[English](README.md) · [Русский](README.ru.md)

MoonCAD is a Windows x64 AutoCAD add-in for **as-built façade drawings and measured floor plans from LiDAR and SLAM point clouds**. Work from RCP or RCS scans in model space and trace the resulting views as ordinary DWG geometry.

## Install

| | |
| --- | --- |
| **[↓ Download the latest MoonCAD installer](https://github.com/myym00n/MoonCAD/releases/latest/download/MoonCAD-Setup.exe)** | [Release notes and SHA-256](https://github.com/myym00n/MoonCAD/releases/latest) |
| **Requires** | Full Autodesk AutoCAD 2025 for Windows x64 |

1. Close AutoCAD and run `MoonCAD-Setup.exe`.
2. Click **Install / Установить** and approve the Windows administrator prompt. Setup copies the embedded add-in and registers it for AutoCAD 2025.
3. Open a drawing in AutoCAD. The **MoonCAD** ribbon appears automatically. Enter `FPRIBBON` if you need to open it again.
4. To choose the language, open **MoonCAD → Tools → Language / Язык** or enter `FPLANGUAGE`. Select **English** or **Русский**, then restart AutoCAD. MoonCAD remembers your choice. Its command names are identical in both languages.

The public preview installer is unsigned. Its release includes a SHA-256 checksum. In PowerShell, `Get-FileHash .\MoonCAD-Setup.exe -Algorithm SHA256` gives the value to compare. For updates, use **MoonCAD → Updates** (`FPUPDATES`). Reopen the installer and choose **Disable / Отключить** to turn off autoload.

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

MoonCAD is in active development. If you work with point clouds and would like to collaborate on AutoCAD tools for surveying and drafting, get in touch. [Email](mailto:gametimtv1567@gmail.com) · [Discord](https://discord.gg/UV3TsjapS)

For bug reports and feature requests, [open a GitHub issue](https://github.com/myym00n/MoonCAD/issues/new).

## Buy me a coffee

If MoonCAD helped with your survey or drafting work, you can buy me a coffee once the support links are added here. The project already has a [funding configuration](.github/FUNDING.yml) ready for those links.
