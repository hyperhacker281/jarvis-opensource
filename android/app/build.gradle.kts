import java.net.HttpURLConnection
import java.net.URI
import java.security.MessageDigest

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

/**
 * "Hey Jarvis" models from the openWakeWord v0.5.1 release, downloaded at build time (checked against SHA-256)
 * into generated assets under wake/. Nothing large is committed.
 */
abstract class FetchWakeModels : DefaultTask() {
    @get:Input abstract val models: MapProperty<String, String>
    @get:OutputDirectory abstract val outputDir: DirectoryProperty

    @TaskAction
    fun fetch() {
        val dir = outputDir.get().asFile.resolve("wake").apply { mkdirs() }
        for ((name, sha) in models.get()) {
            val f = dir.resolve(name)
            if (f.isFile && sha256(f.readBytes()) == sha) continue
            val url = "https://github.com/dscripka/openWakeWord/releases/download/v0.5.1/$name"
            var bytes: ByteArray? = null
            for (attempt in 1..3) {
                try {
                    val c = URI(url).toURL().openConnection() as HttpURLConnection
                    c.connectTimeout = 30_000; c.readTimeout = 60_000; c.instanceFollowRedirects = true
                    bytes = c.inputStream.use { it.readBytes() }
                    break
                } catch (e: Exception) {
                    if (attempt == 3) throw GradleException("could not download $url", e)
                    Thread.sleep(3000L * attempt)
                }
            }
            val got = sha256(bytes!!)
            if (got != sha) throw GradleException("$name: SHA-256 $got, expected $sha")
            f.writeBytes(bytes)
        }
    }

    private fun sha256(b: ByteArray) = MessageDigest.getInstance("SHA-256").digest(b).joinToString("") { "%02x".format(it) }
}

val fetchWakeModels = tasks.register<FetchWakeModels>("fetchWakeModels") {
    models.set(mapOf(
        "melspectrogram.onnx" to "ba2b0e0f8b7b875369a2c89cb13360ff53bac436f2895cced9f479fa65eb176f",
        "embedding_model.onnx" to "70d164290c1d095d1d4ee149bc5e00543250a7316b59f31d056cff7bd3075c1f",
        "hey_jarvis_v0.1.onnx" to "94a13cfe60075b132f6a472e7e462e8123ee70861bc3fb58434a73712ee0d2cb",
    ))
    outputDir.set(layout.buildDirectory.dir("generated/wakeModels"))
}

/**
 * The call-audio helper (tap/TapServer.java) runs as the shell user via app_process. Loading it from the whole
 * 66 MB app took over a minute on the owner's phone, so it is built into its own tiny dex (assets/tap/tap.dex),
 * the way scrcpy ships its server. It only uses framework classes.
 */
abstract class BuildTapDex : DefaultTask() {
    @get:InputFile abstract val source: RegularFileProperty
    @get:InputFile abstract val androidJar: RegularFileProperty
    @get:Input abstract val d8: Property<String>
    @get:OutputDirectory abstract val outputDir: DirectoryProperty

    @TaskAction
    fun build() {
        val classes = temporaryDir.resolve("classes").apply { deleteRecursively(); mkdirs() }
        val javac = javax.tools.ToolProvider.getSystemJavaCompiler() ?: throw GradleException("no javac")
        val rc = javac.run(null, null, null, "-source", "11", "-target", "11", "-Xlint:-options", "-nowarn",
            "-classpath", androidJar.get().asFile.path, "-d", classes.path, source.get().asFile.path)
        if (rc != 0) throw GradleException("javac failed for TapServer")
        val out = outputDir.get().asFile.resolve("tap").apply { deleteRecursively(); mkdirs() }
        val files = classes.walkTopDown().filter { it.isFile && it.name.endsWith(".class") }.map { it.path }.toList()
        val p = ProcessBuilder(listOf(d8.get(), "--release", "--min-api", "31", "--lib", androidJar.get().asFile.path, "--output", out.path) + files)
            .redirectErrorStream(true).start()
        val log = p.inputStream.bufferedReader().readText()
        if (p.waitFor() != 0) throw GradleException("d8 failed: $log")
        out.resolve("classes.dex").renameTo(out.resolve("tap.dex"))
    }
}

val tapDex = tasks.register<BuildTapDex>("buildTapDex") {
    val sdk = androidComponents.sdkComponents.sdkDirectory
    source.set(layout.projectDirectory.file("tap/TapServer.java"))
    androidJar.set(sdk.map { it.file("platforms/android-35/android.jar") })
    d8.set(sdk.map { d -> d.asFile.resolve("build-tools").listFiles()!!.filter { it.resolve("d8").isFile }.maxBy { it.name }.resolve("d8").path })
    outputDir.set(layout.buildDirectory.dir("generated/tapDex"))
}

androidComponents {
    onVariants { v ->
        v.sources.assets?.addGeneratedSourceDirectory(fetchWakeModels, FetchWakeModels::outputDir)
        v.sources.assets?.addGeneratedSourceDirectory(tapDex, BuildTapDex::outputDir)
    }
}

android {
    namespace = "org.selfhosted.jarvis"
    compileSdk = 36
    buildFeatures { buildConfig = true }

    defaultConfig {
        applicationId = "org.selfhosted.jarvis"
        minSdk = 26
        targetSdk = 35
        val jarvisUrl = providers.gradleProperty("jarvisUrl").orElse("https://jarvis.example.invalid").get()
        val downloadPrefix = providers.gradleProperty("trustedDownloadPrefix").orElse("").get()
        require(listOf(jarvisUrl, downloadPrefix).all { it.isEmpty() || it.matches(Regex("https://[a-zA-Z0-9._:/-]+")) })
        buildConfigField("String", "JARVIS_URL", "\"$jarvisUrl\"")
        buildConfigField("String", "TRUSTED_DOWNLOAD_PREFIX", "\"$downloadPrefix\"")
        versionCode = (System.getenv("VERSION_CODE") ?: "1").toInt()
        versionName = System.getenv("VERSION_NAME") ?: "1.0-dev"
        // onnxruntime ships native code per ABI: phones only
        ndk { abiFilters += listOf("arm64-v8a", "armeabi-v7a") }
    }

    // The release key lives only in GitHub secrets; CI writes it to a temp file.
    signingConfigs {
        create("release") {
            System.getenv("KEYSTORE_FILE")?.let {
                storeFile = file(it)
                storePassword = System.getenv("KEYSTORE_PASSWORD")
                keyAlias = System.getenv("KEY_ALIAS")
                keyPassword = System.getenv("KEY_PASSWORD")
            }
        }
    }
    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.getByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    // runs the openWakeWord "hey jarvis" models (WakeWord.kt)
    implementation("com.microsoft.onnxruntime:onnxruntime-android:1.32.0")
    // call translate: built-in wireless-debugging link (ShellHelper) that starts the shell-level call-audio helper
    implementation("com.github.MuntashirAkon:libadb-android:3.1.1")
    implementation("org.conscrypt:conscrypt-android:2.9.0")
    implementation("org.bouncycastle:bcpkix-jdk15to18:1.87")
    // meeting assistant: keeps Jarvis' boxes out of screenshots / screen sharing (SurfaceControl skip-screenshot, a hidden API)
    implementation("org.lsposed.hiddenapibypass:hiddenapibypass:6.1")
    // + ML Kit offline translation
    implementation("com.google.mlkit:translate:17.0.3")
}

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}
