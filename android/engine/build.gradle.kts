plugins { id("com.android.library") }

val pdfiumVariant = (findProperty("pdfium") as String?) ?: "v8"
val pdfiumDir = rootProject.file("ThirdParty/pdfium-$pdfiumVariant").absolutePath

android {
    namespace = "local.readerdeck.engine"
    compileSdk = 35
    ndkVersion = "30.0.16248370"
    defaultConfig {
        minSdk = 29
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        ndk { abiFilters += "arm64-v8a" }
        externalNativeBuild { ndkBuild { arguments += listOf("PDFIUM_DIR=$pdfiumDir") } }
        buildConfigField("String", "PDFIUM_VARIANT", "\"$pdfiumVariant\"")
    }
    buildFeatures { buildConfig = true }
    externalNativeBuild { ndkBuild { path = file("src/main/jni/Android.mk") } }
    // The generated corpus (and any hand-supplied files) ship as test assets.
    sourceSets["androidTest"].assets.srcDirs(rootProject.file("../testpdfs/generated"), rootProject.file("../testpdfs/manual"))
    androidResources { ignoreAssetsPattern = "!_work:!*.pem:!README.md" }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    api("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.10.2")
    androidTestImplementation("androidx.test:runner:1.7.0")
    androidTestImplementation("androidx.test.ext:junit:1.3.0")
    androidTestImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.10.2")
}
