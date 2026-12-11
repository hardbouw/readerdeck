plugins { id("com.android.library") }

val pdfiumVariant = (findProperty("pdfium") as String?) ?: "v8"
val pdfiumDir = rootProject.file("ThirdParty/pdfium-$pdfiumVariant").absolutePath
// libpdfium.so laid out as jniLibs/<abi>/ for packaging (the download has it in lib/).
val pdfiumJniLibs: File = layout.buildDirectory.dir("pdfium-jniLibs/$pdfiumVariant").get().asFile
val copyPdfiumJniLibs = tasks.register<Copy>("copyPdfiumJniLibs") {
    from("$pdfiumDir/lib/libpdfium.so")
    into(File(pdfiumJniLibs, "arm64-v8a"))
}
tasks.named("preBuild") { dependsOn(copyPdfiumJniLibs) }

android {
    namespace = "local.readerdeck.engine"
    compileSdk = 35
    ndkVersion = "30.0.16248370"
    defaultConfig {
        minSdk = 29
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        ndk { abiFilters += "arm64-v8a" }
        externalNativeBuild { cmake { arguments += listOf("-DPDFIUM_DIR=$pdfiumDir", "-DANDROID_STL=none") } }
        buildConfigField("String", "PDFIUM_VARIANT", "\"$pdfiumVariant\"")
    }
    buildFeatures { buildConfig = true }
    externalNativeBuild { cmake { path = file("src/main/jni/CMakeLists.txt"); version = "4.1.2" } }
    // CMake links libpdfium.so but doesn't package it, so it goes in as a jniLib.
    sourceSets["main"].jniLibs.srcDir(pdfiumJniLibs)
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
