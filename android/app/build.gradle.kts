import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
}

/** Environment variable first (CI), then Gradle property (-P / gradle.properties). */
fun config(name: String): String? =
    providers.environmentVariable(name).orNull?.takeIf { it.isNotBlank() }
        ?: providers.gradleProperty(name).orNull?.takeIf { it.isNotBlank() }

val shamashVersionName: String = config("SHAMASH_VERSION_NAME") ?: "0.1.0"
val shamashVersionCode: Int = config("SHAMASH_VERSION_CODE")?.toInt() ?: 1

// -PfakeTranscriber=true builds an APK that never calls ElevenLabs.
val fakeTranscriber: Boolean = config("fakeTranscriber")?.toBoolean() ?: false

// Debug-only override of the paired PC: -PpcLinkUrl=wss://host:8777/ (env SHAMASH_PC_LINK_URL) with
// -PpcLinkToken=<t> (env SHAMASH_LINK_TOKEN) and optionally -PpcLinkPin=<sha256 hex of the certificate>.
// Without a pin the debug build trusts any certificate. Release builds ignore all three (blanked below).
val pcLinkUrl: String = config("SHAMASH_PC_LINK_URL") ?: config("pcLinkUrl") ?: ""
val pcLinkToken: String = config("SHAMASH_LINK_TOKEN") ?: config("pcLinkToken") ?: ""
val pcLinkPin: String = config("SHAMASH_LINK_PIN") ?: config("pcLinkPin") ?: ""

// Debug-only override of the self-update feed (the GitHub "latest release" JSON): -PupdateFeedUrl=http://10.0.2.2:18000/latest.json
// (env SHAMASH_UPDATE_FEED_URL). Empty means GitHub. Release builds blank it and accept only https:// URLs.
val updateFeedUrl: String = config("SHAMASH_UPDATE_FEED_URL") ?: config("updateFeedUrl") ?: ""

// -Pstandalone=true: an unpaired phone talks to ElevenLabs directly (the old mode). Otherwise it shows
// "not connected to the PC" until it is paired.
val standalone: Boolean = config("standalone")?.toBoolean() ?: false

// Default home server URL for the manual pairing form (a public hostname, not a secret; may be empty).
val homeUrlDefault: String = config("SHAMASH_HOME_URL") ?: config("homeUrl") ?: ""

fun bcString(v: String) = "\"${v.replace("\\", "\\\\").replace("\"", "\\\"")}\""

// ElevenLabs key: environment ELEVENLABS_KEY first, then elevenlabs.key in android/local.properties.
val elevenLabsKey: String = run {
    val fromEnv = providers.environmentVariable("ELEVENLABS_KEY").orNull?.takeIf { it.isNotBlank() }
    val localProps = rootProject.file("local.properties")
    val fromFile = if (localProps.exists()) {
        Properties().also { p -> localProps.inputStream().use { p.load(it) } }
            .getProperty("elevenlabs.key")?.takeIf { it.isNotBlank() }
    } else null
    fromEnv ?: fromFile ?: if (!standalone && !fakeTranscriber) "" else throw GradleException(
        "ElevenLabs API key not configured. Provide it either as the ELEVENLABS_KEY " +
            "environment variable (build.sh reads it from <repo>/.env) or as " +
            "elevenlabs.key=... in android/local.properties.",
    )
}

// Release signing contract: all four env vars, keystore path in SHAMASH_KEYSTORE_FILE.
// Without SHAMASH_KEYSTORE_FILE the release APK is left unsigned (never debug-signed).
val releaseKeystore: String? = providers.environmentVariable("SHAMASH_KEYSTORE_FILE").orNull?.takeIf { it.isNotBlank() }

android {
    namespace = "net.backslasher.shamash"
    compileSdk = 37

    defaultConfig {
        applicationId = "net.backslasher.shamash"
        minSdk = 33
        targetSdk = 37
        versionCode = shamashVersionCode
        versionName = shamashVersionName
        buildConfigField("String", "ELEVENLABS_KEY", "\"$elevenLabsKey\"")
        buildConfigField("String", "PC_LINK_URL", bcString(pcLinkUrl))
        buildConfigField("String", "PC_LINK_TOKEN", bcString(pcLinkToken))
        buildConfigField("String", "PC_LINK_PIN", bcString(pcLinkPin))
        buildConfigField("String", "UPDATE_FEED_URL", bcString(updateFeedUrl))
        buildConfigField("String", "HOME_URL_DEFAULT", bcString(homeUrlDefault))
        buildConfigField("boolean", "STANDALONE", standalone.toString())
        buildConfigField("boolean", "FAKE_TRANSCRIBER", fakeTranscriber.toString())
    }

    signingConfigs {
        if (releaseKeystore != null) {
            create("release") {
                storeFile = file(releaseKeystore)
                storePassword = providers.environmentVariable("SHAMASH_KEYSTORE_PASSWORD").orNull
                keyAlias = providers.environmentVariable("SHAMASH_KEY_ALIAS").orNull
                keyPassword = providers.environmentVariable("SHAMASH_KEY_PASSWORD").orNull
            }
        }
    }

    buildTypes {
        debug {
            // testOnly lets device owner be removed over adb; install with `adb install -t`. A testOnly APK
            // cannot be installed by the self-updater (INSTALL_FAILED_TEST_ONLY), so the emulator test of the
            // update builds with -PtestOnly=false (env SHAMASH_TEST_ONLY=false).
            manifestPlaceholders["testOnly"] = config("SHAMASH_TEST_ONLY") ?: config("testOnly") ?: "true"
        }
        release {
            manifestPlaceholders["testOnly"] = "false"
            buildConfigField("String", "PC_LINK_URL", "\"\"")
            buildConfigField("String", "PC_LINK_TOKEN", "\"\"")
            buildConfigField("String", "PC_LINK_PIN", "\"\"")
            buildConfigField("String", "UPDATE_FEED_URL", "\"\"")
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro",
            )
            signingConfig = if (releaseKeystore != null) signingConfigs.getByName("release") else null
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    testOptions {
        unitTests {
            isIncludeAndroidResources = true
            isReturnDefaultValues = true // android.util.Log etc. are no-ops in plain JVM tests
        }
    }

    packaging {
        resources {
            excludes += "/META-INF/{AL2.0,LGPL2.1}"
        }
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.viewmodel.compose)

    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.foundation)
    implementation(libs.compose.ui.tooling.preview)
    debugImplementation(libs.compose.ui.tooling)

    implementation(libs.kotlinx.serialization.json)
    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.okhttp)
    implementation(libs.zxing.embedded)
    implementation(libs.zxing.core)

    testImplementation(libs.junit)
    testImplementation(libs.okhttp.mockwebserver)
    testImplementation(libs.okhttp.tls)
    testImplementation(libs.robolectric)
    testImplementation(libs.androidx.test.core)
    testImplementation(libs.androidx.test.ext.junit)
    testImplementation(libs.kotlinx.coroutines.test)
}

// Live API test is opt-in: -PliveApi=true plus ELEVENLABS_KEY in the environment (build.sh passes it from .env).
tasks.withType<Test>().configureEach {
    systemProperty("shamash.liveApi", providers.gradleProperty("liveApi").orNull ?: "false")
    providers.environmentVariable("ELEVENLABS_KEY").orNull?.let { environment("ELEVENLABS_KEY", it) }
}
