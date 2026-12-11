plugins {
    id("com.android.application") version "9.5.1" apply false
    id("com.android.library") version "9.5.1" apply false
    // AGP 9 compiles Kotlin itself; declaring KGP here pins the Kotlin version it uses (the
    // version AboutKit's Compose code is built with, as in ScanDeck).
    id("org.jetbrains.kotlin.android") version "2.4.21" apply false
    id("org.jetbrains.kotlin.plugin.compose") version "2.4.21" apply false
}
