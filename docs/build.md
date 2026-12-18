# Build and test

Use Windows x64 with .NET 8 SDK, Windows PowerShell 5.1, PowerShell 7, Python 3.11, JDK 17, Android SDK Platform 36.1 and Build Tools 36.0.0. Set ANDROID_HOME to the SDK root. Run the following in PowerShell 7 from the repository root.

## Local development

```powershell
./android-companion/gradlew.bat -p android-companion :app:assembleDebug :app:testDebugUnitTest
$apk = 'android-companion/app/build/outputs/apk/debug/app-debug.apk'
New-Item -ItemType Directory -Force src/MiracastAutoConnect.Desktop/companion
Copy-Item $apk src/MiracastAutoConnect.Desktop/companion/MiracastAutoConnect.apk
dotnet build src/MiracastAutoConnect.Desktop -c Release
./scripts/test.ps1
./scripts/package.ps1 -Apk $apk
```

Local packages in `artifacts/release` contain your debug APK. Keep them separate from public releases. The optional in-app source builder needs Gradle 9.4.1 on PATH. The command-line build uses the included Gradle wrapper.

The offline checks exercise the WPF wizard with fake services, configuration acknowledgements, key capture, settings, recovery, notification sequences, discovery, reconnect and Android Accessibility metadata. No real TV is needed. The [emulator suite](../tests/AndroidTvLab/README.md) has separate prerequisites. Verify video, OEM keys, native notification visibility and device-specific behavior on hardware.

## Check downloaded assets

Save the ZIP, APK and SHA256SUMS.txt from the same GitHub release in a single directory. From a source checkout, run the following command with that directory.

```powershell
./scripts/verify-downloads.ps1 -Directory ./artifacts/release
```

This checks both SHA-256 values, the archive contents and the embedded APK against the standalone APK. To inspect the Android certificate, run `apksigner verify --print-certs MiracastAutoConnect.apk` in the download directory and compare its SHA-256 fingerprint with [the signing certificate fingerprint](../android-companion/signing-cert.sha256).

## Maintainer release

1. Update both version strings, increment Android versionCode, review the release notes and verify the source on Windows. Keep the public certificate fingerprint in `android-companion/signing-cert.sha256`.
2. Configure Actions secrets `ANDROID_RELEASE_KEYSTORE` (base64 PKCS12, alias `miracast`) and `ANDROID_RELEASE_PASSWORD`. Back up signing material securely outside the repository. Future Android updates need the same signing identity.
3. Push a reviewed version tag such as `v1.3.0`. The [release workflow](../.github/workflows/release.yml) validates versions, runs tests, builds the APK, verifies its signer, bundles the desktop and creates GitHub provenance attestations for the ZIP, APK and EXE before publishing a pre-release. Signing secrets are used only by the signing step.
4. If the tag exists but no workflow started, run **Build and publish** from main with that exact tag. Check for an existing release or draft first.
5. Check the downloads, SHA-256 sums, Android certificate, archive contents and the Pages links. Run both clean setup and upgrade tests in the emulator. When promoting a tested build, keep the same files, update the release notes and confirm that the GitHub Latest tag matches the site. Use versioned URLs for pre-releases. The site source is `docs/` on main.

Keep credentials, generated binaries, ADB keys and device logs out of commits. Never send release signing material to contributors.

## Check the website before updating Pages

Save the public release metadata and the three assets in a new directory. Run this in PowerShell 7 from the repository root. Replace the tag for a future release. Update the version and download URLs in both README.md and docs/index.html first.

```powershell
$tag = 'v1.3.0'
$dir = "artifacts/check-$tag"
New-Item -ItemType Directory -Force $dir
gh api "repos/DenysSepta/Miracast-AutoConnect/releases/tags/$tag" | Set-Content "$dir/release.json" -Encoding utf8
gh release download $tag -D $dir
./scripts/verify-downloads.ps1 -Directory $dir
python scripts/check-site.py $dir --update
python scripts/check-site.py $dir
```

The check compares site and README links, pre-release status, download sizes and SHA-256 hashes with GitHub. The update option writes decimal MB labels only after checking all downloads. The two emulator reports beside the HTML must contain the release APK hash and a complete set of passing checks. After Pages deploys, save the live HTML and both JSON reports together and pass the HTML path with `--page` to repeat the check.
