import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
}

/** Environment variable first (CI), then Gradle property (-P / gradle.properties). Same as :app. */
fun config(name: String): String? =
    providers.environmentVariable(name).orNull?.takeIf { it.isNotBlank() }
        ?: providers.gradleProperty(name).orNull?.takeIf { it.isNotBlank() }

val shamashVersionName: String = config("SHAMASH_MONITOR_VERSION_NAME") ?: "0.1.0"
val shamashVersionCode: Int = config("SHAMASH_MONITOR_VERSION_CODE")?.toInt() ?: 1

// Own version line (not SHAMASH_VERSION_*, which belongs to the kiosk app). Same release signing contract as :app (same keystore, so one key for both APKs).
val releaseKeystore: String? = providers.environmentVariable("SHAMASH_KEYSTORE_FILE").orNull?.takeIf { it.isNotBlank() }

android {
    namespace = "net.backslasher.shamash.monitor"
    compileSdk = 37

    defaultConfig {
        applicationId = "net.backslasher.shamash.monitor"
        minSdk = 33
        targetSdk = 37
        versionCode = shamashVersionCode
        versionName = shamashVersionName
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
        release {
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
    }

    testOptions {
        unitTests {
            isReturnDefaultValues = true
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

    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.foundation)

    implementation(libs.kotlinx.serialization.json)
    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.okhttp)

    testImplementation(libs.junit)
}
