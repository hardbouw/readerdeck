pluginManagement {
    repositories { google(); mavenCentral(); gradlePluginPortal() }
}
dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories { google(); mavenCentral() }
}
rootProject.name = "ReaderDeck"
include(":engine", ":app")

// The shared About page lives in its own project (AboutKit, in Coding Projects). Every build
// uses its current version, so a change there reaches this app with its next release. The page's
// ReaderDeck part (changelog, licences) is ../about-page.json.
include(":about")
project(":about").projectDir = file("../../Documents/Coding Projects/AboutKit/about")
