<img width="1741" height="972" alt="스크린샷 2026-06-23 202959" src="https://github.com/user-attachments/assets/879d88b5-d19f-4f8d-a515-ec1a1a76ae43" />

# Mac AMD GPU BootCamp Driver Studio Release 1.1.1 — 25.2.1 Anchor Only

AMD Boot Camp Driver Studio is an unofficial utility that prepares, verifies, locally signs, installs, backs up, and restores a compatible AMD driver package for the Radeon Pro 5500M found in the 2019 16-inch MacBook Pro.

This project is currently limited to a specific Boot Camp setup. It is not a universal AMD Boot Camp driver package.

[![26.6.x Discontinuation Notice](https://img.shields.io/badge/26.6.x-Discontinued_(Copyright%2FEULA)-D32F2F?style=for-the-badge&logo=amd&logoColor=white)](docs/OFFICIAL-CHANNEL-BACKLOG.md)
[![26.6.x 중단 안내](https://img.shields.io/badge/26.6.x-중단_안내_(저작권%2FEULA)-B71C1C?style=for-the-badge)](docs/OFFICIAL-CHANNEL-BACKLOG.md)
[![Technical validation notes](https://img.shields.io/badge/26.6.x-Technical_Notes-607D8B?style=for-the-badge)](docs/26.6.x-TECHNICAL-NOTES.md)
[![기술 검증 기록](https://img.shields.io/badge/26.6.x-기술_검증_기록-546E7A?style=for-the-badge)](docs/26.6.x-TECHNICAL-NOTES.md)

## Current Supported Environment

* MacBook Pro 16-inch, 2019
* AMD Radeon Pro 5500M
* Hardware ID: `PCI\VEN_1002&DEV_7340&SUBSYS_020F106B&REV_40`
* Windows 10/11 64-bit through Boot Camp
* **AMD Software: Adrenalin Edition 25.2.1 (Verified WHQL anchor)**

Other GPUs, Mac models, and driver packages are not currently supported unless a matching verified profile is explicitly added.

The tool stops before making changes unless the detected hardware ID, package structure, file size, and required SHA-256 hashes match the selected profile.

## Discontinued paths

[![Read discontinuation policy](https://img.shields.io/badge/Read-Discontinuation_Policy-1565C0?style=flat-square)](docs/OFFICIAL-CHANNEL-BACKLOG.md)
[![중단 정책 문서 보기](https://img.shields.io/badge/중단_정책-문서_보기-1976D2?style=flat-square)](docs/OFFICIAL-CHANNEL-BACKLOG.md)
[![Technical failure notes](https://img.shields.io/badge/Technical-Failure_Notes-78909C?style=flat-square)](docs/26.6.x-TECHNICAL-NOTES.md)
[![기술 실패 기록](https://img.shields.io/badge/기술_실패-기록_보기-90A4AE?style=flat-square)](docs/26.6.x-TECHNICAL-NOTES.md)

**Due to copyright, EULA, and related licensing concerns, distribution of 26.6.x patch workflows has been discontinued.** AMD Adrenalin **26.6.1** and **26.6.4** profiles and experimental recipes have been **removed** from this repository and will not be maintained or released.

The **25.2.1 WHQL anchor** is the only supported path in this project. It modifies only the INF and catalog — no driver binaries are patched. Users must obtain the original AMD installer from AMD's official website and comply with AMD's license terms.

> **정책 안내 (한국어)**
>
> 저작권, EULA(최종 사용자 사용권 계약), 드라이버 재배포 및 수정 관련 검토 결과, **26.6.x 패치 배포 및 프로필 유지를 중단**했습니다.
> 이 저장소에서는 AMD Adrenalin 26.6.1 / 26.6.4 호환 레시피를 더 이상 제공·유지하지 않으며, 제거된 26.6.x 패치 프로필의 재배포나 포크 요청에 응하지 않습니다.
> 지원 경로는 **25.2.1 WHQL 앵커**뿐이며, AMD 공식 설치 프로그램을 사용자가 직접 받아 AMD 라이선스 조건을 준수해야 합니다.
>
> 기술적 실패 기록(참고용): [docs/26.6.x-TECHNICAL-NOTES.md](docs/26.6.x-TECHNICAL-NOTES.md)

## Project Goal

The goal of this project is to make a reproducible local workflow for preparing a compatible AMD driver package on unsupported Boot Camp hardware.

It is intended to avoid repeated manual file editing by making the process explicit, profile-based, hash-checked, locally signed, and recoverable.

The project does not redistribute AMD driver binaries or pre-patched driver packages. Users must download the original AMD installer directly from AMD's official website.

## Support Status Definitions

| Status | Meaning |
|---|---|
| `Verified` | Tested on the exact target hardware and driver package with successful installation, reboot, and basic functionality checks. |
| `Community Verified` | Confirmed by trusted community testers on the exact target hardware. |
| `Experimental` | Initial testing has been reported or a test profile exists, but stability and recovery behavior are not fully confirmed. |
| `Profile-only` | A profile exists, but it has not been tested on real hardware. |
| `Unsupported` | No valid profile exists, or the hardware/package is known not to work. |

Only `Verified` or clearly documented `Community Verified` profiles should be treated as supported.

## Features

* Downloads the installer from AMD's official domain
* Verifies installer size and SHA-256
* Automatically detects extracted `Display` packages
* Applies Radeon Pro 5500M compatibility patches to the INF only
* Creates a local code-signing certificate
* Signs the modified catalog locally
* Backs up and restores existing OEM drivers
* Blocks automatic driver replacement through Windows Update
* Disables Adrenalin update checks and notifications
* Includes Korean and English interfaces
* Displays download percentage, speed, and remaining time

## Security, Licensing, and Review Status

This project is unofficial and is not affiliated with, endorsed by, sponsored by, or supported by Apple, AMD, or Microsoft.

**26.6.x patch distribution is discontinued.** After review of copyright, EULA, and driver redistribution rules, this repository no longer ships or documents 26.6.1 / 26.6.4 compatibility recipes. Do not request, fork, or redistribute removed 26.6.x patch profiles from this project.

The 25.2.1 WHQL anchor profile does **not** require disabling Mac Secure Boot or enabling Windows Test Mode, and does not patch AMD driver binaries.

## Installation

The application is designed to work best from a clean Windows installation where no AMD graphics driver has been installed.

### Driver Preparation Flow

1. Run `AMD-BootCamp-Driver-Studio.exe` as administrator.
2. Download the verified AMD 25.2.1 installer from the Downloads page.
3. Run the AMD extractor and extract the package to `C:\AMD`.
4. Select **Detect extracted package**.
5. Verify the detected package.
6. Prepare the driver package.
7. Save your work in other apps, then install the prepared driver. The app closes and a separate progress window shows each step and the live log. The current driver is backed up and the new package is copied into the Windows driver store first; only then is the display driver swapped.
8. At the moment of the swap the screen may flicker or appear frozen (the mouse pointer stops too). Do not press the power button: if the display adapter is not running when the installation ends, the progress window restarts Windows by itself after a 10-second countdown, closing open programs without asking. If the screen keeps working, use the Restart now button instead.
9. Open the app again after the restart. It compares the installed driver with the profile and reports the result. An error code shown right after the driver swap (typically Code 43) normally clears with the restart; if it does not, restore the previous driver from the Backups page.

## AMD Driver Download

AMD driver files are not included in this repository or its releases.

Download the installer directly from the [official AMD 25.2.1 release page](https://www.amd.com/en/resources/support-articles/release-notes/RN-RAD-WIN-25-2-1.html#Downloads).

## Distribution

The application uses unpackaged WinUI 3 and requires native Windows App SDK files and resources.

Do not distribute or run the EXE by itself. Download the complete ZIP archive from the Releases page and extract all files before running the application.

AMD driver binaries must not be redistributed with this project.

## Adding Driver Profiles

Support for additional verified driver versions or hardware configurations can be added through JSON profiles without rebuilding the application.

Only publish profiles verified against the exact official AMD package and exact target hardware.

Do not mark a profile as `Verified` unless it has been tested on real hardware.

## Recovery

When an existing OEM display driver is present, the application exports it before replacement.

Use the **Backups** page to:

* Refresh available backups
* Open the selected backup folder
* Restore a previously exported driver (runs in the same progress window as an installation and also needs a restart)

On a clean Windows installation using the Microsoft Basic Display Adapter, no OEM driver is deleted or backed up.

If a prepared driver causes a black screen, boot failure, Device Manager error, or other serious issue, boot into Windows recovery or Safe Mode and remove or roll back the display driver.

## Known Risks

This project may cause or contribute to:

* Driver installation failure
* Device Manager error codes such as Code 43 or Code 31
* Black screen or display output issues
* Blue screen or system instability
* Sleep/wake problems
* Game, DRM, or anti-cheat incompatibility
* Conflicts with endpoint protection software

## What This Tool Does Not Do

This tool does not:

* Include AMD driver binaries
* Distribute modified AMD driver packages
* Bypass AMD, Apple, or Microsoft licensing terms
* Provide official Boot Camp support
* Guarantee stability, performance improvements, or game compatibility
* Support other Mac models or GPUs unless a verified profile is explicitly added
* Modify firmware or VBIOS

The tool is only a helper application for preparing a compatible driver package locally from an official AMD installer downloaded by the user.

## Creator

Development notes and additional information:

[likeitit.tistory.com/210](https://likeitit.tistory.com/210)

## Legal Notice

This project does not distribute AMD, Apple, or Microsoft proprietary driver binaries.

Users must download the original AMD Software installer directly from AMD's official website and agree to AMD's own license terms before using it.

This tool only operates on files already downloaded by the user on their own machine.

This project is not affiliated with, endorsed by, sponsored by, or supported by Apple, AMD, or Microsoft.

All trademarks, product names, driver names, and company names are the property of their respective owners.

## Disclaimer

All product names and trademarks belong to their respective owners.

This repository contains only the helper application and compatibility profiles. It does not contain AMD, Apple, or Microsoft proprietary driver binaries.

---
