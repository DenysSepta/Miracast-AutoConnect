"""Build the TV-only launch target and UDP observer using installed SDK tools."""
import secrets
from zipfile import ZipFile
import shutil
from lab import HERE, LAB, SDK, run, require

BUILD = LAB / "fixture"
FIXTURE = BUILD / "receiver.apk"


def build():
    BUILD.mkdir(parents=True, exist_ok=True)
    bt = SDK / "build-tools/36.0.0"
    android = SDK / "platforms/android-36.1/android.jar"
    if not android.exists():
        android = SDK / "platforms/android-36/android.jar"
    unsigned = BUILD / "unsigned.apk"
    key = BUILD / "lab.p12"
    java = shutil.which("java.exe")
    require(java and android.is_file(), "Need JDK 17 and Android SDK platform 36 or 36.1")
    run([shutil.which("javac.exe"), "-encoding", "UTF-8", "--release", "8",
         "-classpath", android, "-d", BUILD, HERE / "Receiver.java", HERE / "UdpProbe.java"], timeout=90)
    run([java, "-cp", bt / "lib/d8.jar", "com.android.tools.r8.D8", "--min-api", "29", "--lib", android,
         "--output", BUILD, *sorted((BUILD / "dev/miracast/lab").glob("*.class"))], timeout=100)
    run([bt / "aapt2.exe", "link", "-I", android, "--manifest", HERE / "AndroidManifest.xml", "-o", unsigned])
    with ZipFile(unsigned, "a") as out:
        out.write(BUILD / "classes.dex", "classes.dex")
    run([bt / "zipalign.exe", "-f", "4", unsigned, BUILD / "aligned.apk"])
    # The disposable lab signer is independent of every real APK signing key.
    password = BUILD / "lab.pass"
    if not key.exists():
        password.write_text(secrets.token_hex(18), encoding="ascii")
        run([shutil.which("keytool.exe"), "-genkeypair", "-keystore", key, "-alias", "lab",
             "-storetype", "PKCS12", "-storepass:file", password, "-keyalg", "RSA", "-keysize", "2048",
             "-validity", "1000", "-dname", "CN=Local Emulator Fixture"], timeout=60)
    run([java, "-jar", bt / "lib/apksigner.jar", "sign", "--ks", key,
         "--ks-pass", "file:" + str(password), "--out", FIXTURE, BUILD / "aligned.apk"], timeout=60)
    run([java, "-jar", bt / "lib/apksigner.jar", "verify", FIXTURE])
    print("Verified local receiver fixture", flush=True)


if __name__ == "__main__":
    build()
