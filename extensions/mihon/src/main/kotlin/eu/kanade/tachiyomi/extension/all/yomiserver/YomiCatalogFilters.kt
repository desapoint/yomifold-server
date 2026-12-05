package eu.kanade.tachiyomi.extension.all.yomiserver

import eu.kanade.tachiyomi.source.model.Filter
import eu.kanade.tachiyomi.source.model.FilterList
import okhttp3.HttpUrl
import java.io.IOException

internal object YomiCatalogFilters {
    private class Text(label: String, val parameter: String) : Filter.Text(label)

    private class Sort : Filter.Select<String>(
        "Sort by",
        arrayOf("Title A–Z", "Title Z–A", "Recently added", "Oldest added", "Most releases"),
    )

    private class Offset : Filter.Text("Offset results by # pages")
    private class Favorites : Filter.CheckBox("Server favorites only")

    private val sortValues = arrayOf("title", "title-desc", "added", "oldest-added", "files")
    private val pageComparison = Regex("(?:<=|>=|<|>|=)?\\s*[0-9]{1,6}")
    private val ageComparison = Regex("(?:<=|>=|<|>|=)?\\s*[0-9]{1,6}\\s*[hdwmy]", RegexOption.IGNORE_CASE)

    fun list() = FilterList(
        Filter.Header("Separate values with commas. Prefix a value with - to exclude it."),
        Text("Tags", "tags"),
        Text("Categories", "categories"),
        Text("Groups", "groups"),
        Text("Artists", "artists"),
        Text("Parodies", "parodies"),
        Text("Characters", "characters"),
        Filter.Header("Parodies and characters use the server's Parody: and Character: tags."),
        Filter.Header("Added age uses h, d, w, m or y. For example, >20d."),
        Text("Added to Library", "added"),
        Filter.Header("Total indexed pages. For example, >20."),
        Text("Pages", "pages"),
        Sort(),
        Offset(),
        Favorites(),
    )

    fun active(filters: FilterList): Boolean = filters.any {
        when (it) {
            is Text -> it.state.isNotBlank()
            is Sort -> it.state != 0
            is Favorites -> it.state
            else -> false
        }
    }

    fun offset(page: Int, pageSize: Int, filters: FilterList): Long {
        val value = filters.filterIsInstance<Offset>().firstOrNull()?.state.orEmpty().trim()
        val skipPages = if (value.isBlank()) 0 else value.toIntOrNull()?.takeIf { it in 0..10_000 }
            ?: throw IOException("Enter a page offset from 0 to 10000.")
        return (page - 1L + skipPages) * pageSize
    }

    fun apply(url: HttpUrl.Builder, filters: FilterList) {
        for (filter in filters) {
            when (filter) {
                is Text -> {
                    val value = filter.state.trim()
                    if (value.isBlank()) continue
                    when (filter.parameter) {
                        "added" -> if (!ageComparison.matches(value)) throw IOException("Enter an age such as >20d.")
                        "pages" -> if (!pageComparison.matches(value)) throw IOException("Enter a page count such as >20.")
                    }
                    url.addQueryParameter(filter.parameter, value)
                }
                is Sort -> if (filter.state != 0) url.addQueryParameter("sort", sortValues[filter.state])
                is Favorites -> if (filter.state) url.addQueryParameter("favorites", "true")
                else -> Unit
            }
        }
    }
}
