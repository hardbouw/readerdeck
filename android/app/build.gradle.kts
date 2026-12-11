plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "local.readerdeck.app"
    // 37: AboutKit (Compose) needs it. targetSdk stays 35, so the Views screens keep their
    // edge-to-edge opt-out (see res/values/themes.xml).
    compileSdk = 37
    defaultConfig {
        applicationId = "local.readerdeck.app"
        minSdk = 29
        targetSdk = 35
        versionCode = 1
        versionName = "0.1.0"
        ndk { abiFilters += "arm64-v8a" }
    }
    buildTypes {
        // Personal use: release is signed with the debug key (no Play Store).
        release { signingConfig = signingConfigs.getByName("debug"); isMinifyEnabled = false }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    // Compose only for the shared About page (AboutActivity); the rest of the app is Views.
    buildFeatures { compose = true }
}

dependencies {
    implementation(project(":engine"))
    implementation(project(":about"))
    val composeBom = platform("androidx.compose:compose-bom:2026.09.00")
    implementation(composeBom)
    implementation("androidx.compose.material3:material3")
    implementation("androidx.activity:activity-compose:1.13.0")
}
