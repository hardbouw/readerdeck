plugins { id("com.android.application") }

android {
    namespace = "local.readerdeck.app"
    compileSdk = 35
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
}

dependencies { implementation(project(":engine")) }
