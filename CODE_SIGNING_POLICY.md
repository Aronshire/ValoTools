# Code signing policy

## Current status

ValoTools 1.2.8 and earlier Windows installers are **unsigned**. The project is seeking a trusted code signing route; a release must not be described as signed until its Authenticode signature has been verified. Adding the MIT license does not sign existing files.

## Team roles

The maintained source and build scripts are in [Aronshire/ValoTools](https://github.com/Aronshire/ValoTools):

- **Author, Committer, and Reviewer:** [Aronshire](https://github.com/Aronshire) (contributions from other authors are reviewed before merging).
- **Release Approver:** [Aronshire](https://github.com/Aronshire).

## Intended release procedure

A release is built on a GitHub-hosted Windows runner (`.github/workflows/release.yml`) from a `vX.Y.Z` tag matching `Version` in `ValoTools.csproj` and `AppVersion` in `installer/ValoTools.iss`. Only ValoTools' own compiled binaries (`ValoTools.exe`, `ValoTools.dll`) and the resulting Inno Setup installer (`ValoTools-Setup-X.Y.Z.exe`) are submitted for project code signing; bundled Microsoft .NET runtime libraries retain their original Microsoft signatures.

### SignPath Foundation (CI release signing)

If SignPath Foundation accepts the project, release signing will use SignPath.io with a certificate issued to SignPath Foundation:

1. Each release signing request requires manual approval by the Release Approver.
2. `.github/workflows/release.yml` activates the two-stage SignPath pipeline once `SIGNPATH_ORGANIZATION_ID` (repository variable) and `SIGNPATH_API_TOKEN` (repository secret) are configured:
   - **`app-binaries` artifact configuration:** signs `ValoTools.exe` and `ValoTools.dll` prior to installer packaging.
     ```xml
     <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
       <zip-file>
         <pe-file path="ValoTools.exe" product-name="ValoTools">
           <authenticode-sign />
         </pe-file>
         <pe-file path="ValoTools.dll" product-name="ValoTools">
           <authenticode-sign />
         </pe-file>
       </zip-file>
     </artifact-configuration>
     ```
   - **`installer` artifact configuration:** signs `ValoTools-Setup-X.Y.Z.exe` produced by Inno Setup.
     ```xml
     <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
       <zip-file>
         <pe-file path="ValoTools-Setup-*.exe" product-name="ValoTools">
           <authenticode-sign />
         </pe-file>
       </zip-file>
     </artifact-configuration>
     ```
3. Both stages verify `Get-AuthenticodeSignature` (`Status -eq 'Valid'`) on the returned files before publishing the GitHub Release asset. Once active, the release page and this document will state: *"Free code signing provided by SignPath.io, certificate by SignPath Foundation."* Until that integration is active, the GitHub release asset remains unsigned.

### Local `signtool.exe` support (`installer/build.ps1`)

For local or cloud-HSM certificate signing (e.g., Certum SimplySign / Windows Certificate Store or PFX), `installer/build.ps1` supports SHA-256 Authenticode signing with RFC 3161 timestamping (`-SignThumbprint`, `-SignSubjectName`, or `-SignPfxPath`, plus `-RequireSignature`), signing `ValoTools.exe`, `ValoTools.dll`, the Inno Setup uninstaller, and `ValoTools-Setup-X.Y.Z.exe`.

## Privacy

This program does not transfer any information to developer-operated networked systems. Local Riot Client connections and public catalog requests are documented in detail in the [privacy policy](PRIVACY.md). Windows installation and uninstallation are described in the [README](README.md).
