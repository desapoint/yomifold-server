package eu.kanade.tachiyomi.extension.all.yomiserver

import android.content.Context
import android.text.InputType
import androidx.preference.EditTextPreference
import androidx.preference.PreferenceScreen
import eu.kanade.tachiyomi.network.HttpException
import eu.kanade.tachiyomi.network.awaitSuccess
import eu.kanade.tachiyomi.source.ConfigurableSource
import eu.kanade.tachiyomi.source.model.FilterList
import eu.kanade.tachiyomi.source.model.MangasPage
import eu.kanade.tachiyomi.source.model.Page
import eu.kanade.tachiyomi.source.model.SChapter
import eu.kanade.tachiyomi.source.model.SManga
import eu.kanade.tachiyomi.source.model.SMangaUpdate
import eu.kanade.tachiyomi.source.online.HttpSource
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import uy.kohesive.injekt.Injekt
import uy.kohesive.injekt.api.get
import java.io.IOException
import java.util.concurrent.TimeUnit

class YomiServer : HttpSource(), ConfigurableSource {
    override val id = 0x594F4D4953455256L
    override val name = "Yomi Server"
    override val lang = "all"
    override val supportsLatest = true

    private val preferences by lazy { Injekt.get<Context>().getSharedPreferences("source_$id", Context.MODE_PRIVATE) }
    override val baseUrl get() = parseAddress(preferences.getString(ADDRESS, ""))?.toString()?.removeSuffix("/") ?: "about:blank"

    override val client = OkHttpClient.Builder()
        .followRedirects(false)
        .followSslRedirects(false)
        .readTimeout(90, TimeUnit.SECONDS)
        .addInterceptor { chain ->
            val origin = parseAddress(preferences.getString(ADDRESS, ""))
                ?: throw IOException("Enter the Yomifold Server address in source settings.")
            val request = chain.request()
            val url = request.url
            if (url.scheme != origin.scheme || url.host != origin.host || url.port != origin.port ||
                url.username.isNotEmpty() || url.password.isNotEmpty() ||
                (url.encodedPath != API && !url.encodedPath.startsWith("$API/")) || request.method != "GET"
            ) throw IOException("This item is from a different Yomifold Server.")
            val token = preferences.getString(TOKEN, "").orEmpty().trim()
            if (!TOKEN_PATTERN.matches(token)) throw IOException("Enter a reader token in source settings.")
            chain.proceed(request.newBuilder().header("Authorization", "Bearer $token").build()).let { response ->
                when (response.code) {
                    401 -> {
                        response.close()
                        throw IOException("The server rejected the reader token. Create a token in Yomifold Server settings.")
                    }
                    409 -> {
                        response.close()
                        throw IOException("This item is from a different Yomifold Server.")
                    }
                    else -> response
                }
            }
        }
        .build()

    override fun setupPreferenceScreen(screen: PreferenceScreen) {
        screen.addPreference(EditTextPreference(screen.context).apply {
            key = ADDRESS
            title = "Server address"
            summary = "For example, http://192.168.1.10:8787"
            setOnBindEditTextListener { it.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI }
            setOnPreferenceChangeListener { _, value -> (value as? String)?.let { it.isBlank() || parseAddress(it) != null } == true }
        })
        screen.addPreference(EditTextPreference(screen.context).apply {
            key = TOKEN
            title = "Reader token"
            summary = "Create one under Settings → Mihon reading access in Yomifold Server."
            setOnBindEditTextListener { it.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD }
            setOnPreferenceChangeListener { _, value -> (value as? String)?.let { it.isBlank() || TOKEN_PATTERN.matches(it.trim()) } == true }
        })
    }

    override suspend fun getPopularManga(page: Int) = catalog(page, "series")

    override suspend fun getLatestUpdates(page: Int) = catalog(page, "series/latest")

    override fun getFilterList() = YomiCatalogFilters.list()

    override suspend fun getSearchManga(page: Int, query: String, filters: FilterList) = catalog(page, "series", query, filters)

    private suspend fun catalog(
        page: Int,
        endpoint: String,
        search: String = "",
        filters: FilterList = FilterList(),
    ): MangasPage {
        val server = connect()
        val offset = YomiCatalogFilters.offset(page, PAGE_SIZE, filters)
        val catalogEndpoint = if (YomiCatalogFilters.active(filters)) "series/filter" else endpoint
        val url = server.url(catalogEndpoint).newBuilder()
            .addQueryParameter("offset", offset.toString())
            .addQueryParameter("limit", PAGE_SIZE.toString())
            .addQueryParameter("search", search.trim().take(160))
            .also { YomiCatalogFilters.apply(it, filters) }
            .build()
        val result = try {
            fetch(url)
        } catch (e: HttpException) {
            if (e.code != 404 || catalogEndpoint == endpoint) throw e
            throw IOException("Update Yomifold Server to filter the catalog.", e)
        }
        val rows = result.getJSONArray("items")
        val items = List(rows.length()) { index ->
            val row = rows.getJSONObject(index)
            val root = checked(row.getString("rootId"), UUID)
            val key = checked(row.getString("key"), SERIES_KEY)
            manga(server, "series/$root/$key", row)
        }
        return MangasPage(items, offset + items.size < result.getLong("total"))
    }

    override suspend fun getMangaUpdate(
        manga: SManga,
        chapters: List<SChapter>,
        fetchDetails: Boolean,
        fetchChapters: Boolean,
    ): SMangaUpdate {
        if (!fetchDetails && !fetchChapters) return SMangaUpdate(manga, chapters)
        val match = SERIES_PATH.matchEntire(manga.url) ?: throw IOException("Invalid Yomi Server series.")
        val (_, id, root, key) = match.groupValues
        val server = connect(id)
        val path = "series/$root/$key"
        val result = fetch(server.url(path))
        val entries = if (fetchChapters) {
            val rows = result.getJSONArray("chapters")
            List(rows.length()) { index ->
                val row = rows.getJSONObject(index)
                val content = checked(row.getString("contentId"), CONTENT_ID)
                SChapter.create().apply {
                    url = "/$id/chapters/$root/$content"
                    name = row.getString("title")
                    chapter_number = row.optString("chapter").toFloatOrNull() ?: -2F
                }
            }
        } else {
            chapters
        }
        return SMangaUpdate(if (fetchDetails) manga(server, path, result, initialized = true) else manga, entries)
    }

    override suspend fun getPageList(chapter: SChapter): List<Page> {
        val match = CHAPTER_PATH.matchEntire(chapter.url) ?: throw IOException("Invalid Yomi Server chapter.")
        val (_, id, root, content) = match.groupValues
        val server = connect(id)
        val path = "chapters/$root/$content"
        val manifest = fetch(server.url(path))
        val count = manifest.getInt("pageCount")
        val revision = manifest.optInt("pageRevision")
        if (count <= 0) throw IOException("The server returned an empty archive.")
        return List(count) { index ->
            val url = server.url("$path/pages/$index").newBuilder()
            if (revision > 0) url.addQueryParameter("revision", revision.toString())
            Page(index, imageUrl = url.build().toString())
        }
    }

    override fun getMangaUrl(manga: SManga): String = baseUrl

    override fun getChapterUrl(chapter: SChapter): String = baseUrl

    private fun manga(server: Server, path: String, row: JSONObject, initialized: Boolean = false) = SManga.create().apply {
        url = "/${server.id}/$path"
        title = row.getString("title")
        author = row.optString("author").takeIf { !row.isNull("author") && it.isNotBlank() }
        artist = row.optString("artist").takeIf { !row.isNull("artist") && it.isNotBlank() }
        description = row.optString("description").takeIf { !row.isNull("description") && it.isNotBlank() }
        this.initialized = initialized
        if (row.getBoolean("hasCover")) {
            val cover = server.url("$path/cover").newBuilder()
            if (!row.isNull("coverRevision")) cover.addQueryParameter("revision", row.getString("coverRevision"))
            thumbnail_url = cover.build().toString()
        }
    }

    private suspend fun connect(expected: String? = null): Server {
        val origin = parseAddress(preferences.getString(ADDRESS, ""))
            ?: throw IOException("Enter the Yomifold Server address in source settings.")
        val response = try {
            fetch(origin.newBuilder().encodedPath(API).build())
        } catch (error: HttpException) {
            if (error.code != 404) throw error
            throw IOException("Update Yomifold Server to use the Mihon extension.", error)
        }
        val server = checked(response.getString("id"), UUID)
        if (expected != null && expected != server) throw IOException("This item is from a different Yomifold Server.")
        return Server(origin, server)
    }

    private suspend fun fetch(url: HttpUrl): JSONObject = client.newCall(Request.Builder().url(url).build()).awaitSuccess()
        .use { JSONObject(it.body.string()) }

    private fun checked(value: String, pattern: Regex): String {
        if (!pattern.matches(value)) throw IOException("The server returned an invalid identifier.")
        return value
    }

    private fun parseAddress(address: String?): HttpUrl? {
        val value = address.orEmpty().trim()
        val hasScheme = "://" in value
        val url = (if (hasScheme) value else "http://$value").toHttpUrlOrNull() ?: return null
        if (url.username.isNotEmpty() || url.password.isNotEmpty() || url.encodedPath != "/" ||
            url.query != null || url.fragment != null
        ) return null
        val explicitPort = value.trimEnd('/').substringAfterLast(']').contains(':')
        return if (hasScheme || explicitPort) url else url.newBuilder().port(8787).build()
    }

    private class Server(val origin: HttpUrl, val id: String) {
        fun url(path: String): HttpUrl = origin.newBuilder().encodedPath("$API/$path").addQueryParameter("server", id).build()
    }

    companion object {
        private const val ADDRESS = "yomi_address"
        private const val TOKEN = "yomi_reader_token"
        private const val API = "/api/yomi/v1"
        private const val PAGE_SIZE = 50
        private const val UUID_PATTERN = "[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}"
        private const val SERIES_PATTERN = "[a-f0-9]{64}"
        private const val CONTENT_PATTERN = "[a-f0-9]{32}"
        private val UUID = Regex(UUID_PATTERN)
        private val SERIES_KEY = Regex(SERIES_PATTERN)
        private val CONTENT_ID = Regex(CONTENT_PATTERN)
        private val TOKEN_PATTERN = Regex("[a-fA-F0-9]{64}")
        private val SERIES_PATH = Regex("/($UUID_PATTERN)/series/($UUID_PATTERN)/($SERIES_PATTERN)")
        private val CHAPTER_PATH = Regex("/($UUID_PATTERN)/chapters/($UUID_PATTERN)/($CONTENT_PATTERN)")
    }
}
