package local.readerdeck.app

import android.os.Bundle
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.lightColorScheme
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import za.co.hbit.about.AboutScreen
import za.co.hbit.about.AppPage

/**
 * The shared About page (AboutKit, Jetpack Compose). The only Compose screen: the rest of the
 * app is Views. The page itself comes from AboutKit; ReaderDeck's part (changelog, licences) is
 * the about-page.json at the repo root, turned into AppPage.about at build time.
 */
class AboutActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        title = "About ReaderDeck"
        actionBar?.setDisplayHomeAsUpEnabled(true)
        // The page mixes its colours from the MaterialTheme, so take them from the app's own
        // (framework Material Light) theme: its window background, text and accent.
        val a = theme.obtainStyledAttributes(
            intArrayOf(android.R.attr.colorBackground, android.R.attr.textColorPrimary, android.R.attr.colorAccent)
        )
        val background = Color(a.getColor(0, 0xFFFAFAFA.toInt()))
        val text = Color(a.getColor(1, 0xDE000000.toInt()))
        val accent = Color(a.getColor(2, 0xFF009688.toInt()))
        a.recycle()
        val colors = lightColorScheme(
            primary = accent, background = background, onBackground = text, surface = background, onSurface = text,
        )
        setContent {
            MaterialTheme(colorScheme = colors) {
                Surface(Modifier.fillMaxSize(), color = background) {
                    AboutScreen(AppPage.about, onMessage = { Toast.makeText(this, it, Toast.LENGTH_SHORT).show() })
                }
            }
        }
    }

    override fun onNavigateUp(): Boolean {
        finish()
        return true
    }
}
