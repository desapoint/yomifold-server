package fixture;

import eu.kanade.tachiyomi.source.*;
import eu.kanade.tachiyomi.source.model.*;
import java.io.DataInputStream;
import java.nio.charset.StandardCharsets;
import java.util.*;

// Host-only offline contract. Discovery cannot select classes, URLs or grant operations.
public final class CatalogueProfile {
    private static String text(String value) {
        if (value == null || value.length() > 256 || value.trim().isEmpty()) throw new SecurityException();
        for (int i = 0; i < value.length(); i++)
            if (Character.isISOControl(value.charAt(i))) throw new SecurityException();
        return Base64.getEncoder().encodeToString(value.getBytes(StandardCharsets.UTF_8));
    }

    // Keep the original objects for search. Only project bounded paths for the shared form.
    private static void collect(List<?> items, String path, int depth, int[] budget,
                                List<Object> controls, List<String> labels) {
        if (depth > 3 || items.isEmpty() && depth != 0) throw new SecurityException();
        for (Object item : items) {
            if (--budget[0] < 0) throw new SecurityException();
            if (item instanceof Filter.Header) continue;
            Filter<?> filter = (Filter<?>)item;
            String name = filter.getName();
            text(name);
            if (name.contains(" / ") || !name.equals(name.trim())) throw new SecurityException();
            String label = path + name;
            if (item instanceof Filter.Group<?>) {
                collect(((Filter.Group<?>)item).getState(), label + " / ", depth + 1, budget, controls, labels);
            } else {
                if (controls.size() >= 128 || labels.contains(label) || controls.contains(item))
                    throw new SecurityException();
                labels.add(label);
                controls.add(item);
            }
        }
    }

    private static String[] values(Object filter) {
        if (filter instanceof Filter.CheckBox) return new String[]{"No", "Yes"};
        if (filter instanceof Filter.TriState) return new String[]{"Ignore", "Include", "Exclude"};
        if (filter instanceof Filter.Sort) {
            String[] raw = ((Filter.Sort)filter).getValues();
            if (raw.length < 1 || raw.length > 8) throw new SecurityException();
            String[] choices = new String[raw.length * 2];
            for (int i = 0; i < raw.length; i++) {
                text(raw[i]);
                choices[2 * i] = raw[i] + " (descending)";
                choices[2 * i + 1] = raw[i] + " (ascending)";
            }
            if (new HashSet<>(Arrays.asList(raw)).size() != raw.length) throw new SecurityException();
            return choices;
        }
        if (!(filter instanceof Filter.Select<?>)) throw new SecurityException("Unsupported filter");
        Object[] raw = ((Filter.Select<?>)filter).getValues();
        if (raw.length < 1 || raw.length > 16) throw new SecurityException();
        String[] choices = Arrays.copyOf(raw, raw.length, String[].class);
        if (new HashSet<>(Arrays.asList(choices)).size() != raw.length) throw new SecurityException();
        return choices;
    }

    private static void apply(Object filter, int index) {
        if (index < 0 || index >= values(filter).length) throw new SecurityException();
        if (filter instanceof Filter.CheckBox) ((Filter.CheckBox)filter).setState(index == 1);
        else if (filter instanceof Filter.TriState) ((Filter.TriState)filter).setState(index);
        else if (filter instanceof Filter.Sort)
            ((Filter.Sort)filter).setState(new Filter.Sort.Selection(index / 2, index % 2 == 1));
        else ((Filter.Select<?>)filter).setState(index);
    }

    public static String run(Object entry, DataInputStream in) throws Exception {
        boolean factory = entry instanceof SourceFactory;
        if (factory == (entry instanceof CatalogueSource)) throw new SecurityException();
        List<?> sources = factory ? ((SourceFactory)entry).createSources() : Collections.singletonList(entry);
        if (sources.isEmpty() || sources.size() > 8) throw new SecurityException();
        int mode = in.readUnsignedByte();
        boolean broker = mode == 4 || mode == 6 || mode == 7;
        boolean batch = mode == 5;
        if (mode == 4 || batch) mode = 1;
        else if (broker) mode -= 4;
        long wanted = in.readLong();
        StringBuilder output = new StringBuilder();
        Set<Long> ids = new HashSet<>();
        CatalogueCall selected = null;
        FilterList filters = null;
        List<Object> selectedControls = null;
        String previous = null;
        for (Object candidate : sources) {
            CatalogueSource source = (CatalogueSource)candidate;
            long id = source.getId();
            if (id <= 0 || !ids.add(id)) throw new SecurityException();
            CatalogueCall call = new CatalogueCall(source);
            FilterList original = call.filters();
            List<Object> controls = new ArrayList<>();
            List<String> labels = new ArrayList<>();
            collect(original, "", 0, new int[]{160}, controls, labels);
            output.append("S ").append(id).append(' ').append(text(source.getName())).append(' ')
                .append(text(source.getLang())).append(' ').append(source.getSupportsLatest() ? 1 : 0);
            int start = output.length();
            int position = 0;
            for (Object item : controls) {
                Filter<?> filter = (Filter<?>)item;
                String[] choices = values(filter);
                int initial;
                if (filter instanceof Filter.Sort) {
                    Filter.Sort.Selection sort = ((Filter.Sort)filter).getState();
                    if (sort == null || sort.getIndex() < 0 || sort.getIndex() >= choices.length / 2)
                        throw new SecurityException();
                    initial = 2 * sort.getIndex() + (sort.getAscending() ? 1 : 0);
                } else initial = filter instanceof Filter.CheckBox ? ((Filter.CheckBox)filter).getState() ? 1 : 0
                    : (Integer)filter.getState();
                if (initial < 0 || initial >= choices.length) throw new SecurityException();
                // Large trees omit the invariant choice strings for boolean and tri-state leaves.
                if (controls.size() > 8 && (filter instanceof Filter.CheckBox || filter instanceof Filter.TriState)) {
                    output.append(filter instanceof Filter.CheckBox ? " b" : " t").append(initial)
                        .append(':').append(text(labels.get(position++)));
                    if (output.length() - start > 3072) throw new SecurityException();
                    continue;
                }
                output.append(' ').append(filter instanceof Filter.CheckBox ? "check" :
                    filter instanceof Filter.TriState ? "tri" : "select").append(':')
                    .append(text(labels.get(position++))).append(':').append(initial);
                for (String choice : choices) output.append(':').append(text(choice));
                if (output.length() - start > 3072) throw new SecurityException();
            }
            // Reuse only an exactly identical preceding schema, never its live filter objects.
            String definition = output.substring(start);
            if (controls.size() > 8 && definition.equals(previous)) {
                output.setLength(start);
                output.append(" =");
            }
            previous = definition;
            output.append('\n');
            if (output.length() > 3072) throw new SecurityException();
            if (id == wanted) { selected = call; filters = original; selectedControls = controls; }
        }
        if (mode == 0 && wanted == 0) return output.toString();
        if (selected == null || mode < 1 || mode > 3) throw new SecurityException();
        int page = in.readUnsignedByte();
        if (batch) {
            if (page != 1) throw new SecurityException();
            int count = in.readUnsignedByte();
            if (count < 1 || count > 4) throw new SecurityException();
            String[] urls = new String[count];
            for (int i = 0; i < count; i++) {
                int size = in.readUnsignedShort();
                if (size < 1 || size > 512) throw new SecurityException();
                byte[] bytes = new byte[size];
                in.readFully(bytes);
                urls[i] = new String(bytes, StandardCharsets.US_ASCII);
            }
            FixtureFeed.script(in, urls);
        }
        if (broker) {
            int size = in.readUnsignedShort();
            if (size < 1 || size > 512) throw new SecurityException();
            byte[] bytes = new byte[size];
            in.readFully(bytes);
            String target = new String(bytes, StandardCharsets.US_ASCII);
            byte[] binding = java.security.MessageDigest.getInstance("SHA-256").digest(
                ("GET\n" + wanted + "\n" + target).getBytes(StandardCharsets.UTF_8));
            FixtureFeed.script(in, target);
            FixtureFeed.transcript = (index, request) -> {
                if (index != 0 || request.headers().size() != 0 || !target.equals(request.url().toString()))
                    return false;
                System.out.write(2);
                System.out.write(0);
                System.out.write(binding, 0, binding.length);
                System.out.flush();
                return true;
            };
        }
        MangasPage response;
        if (mode == 3) {
            int length = in.readUnsignedShort();
            if (length < 1 || length > 1024) throw new SecurityException();
            byte[] bytes = new byte[length];
            in.readFully(bytes);
            String query = StandardCharsets.UTF_8.newDecoder().decode(java.nio.ByteBuffer.wrap(bytes)).toString();
            text(query);
            for (Object filter : selectedControls) {
                int index = in.readUnsignedByte();
                if (index != 255) apply(filter, index);
            }
            response = selected.search(page, query, filters);
        } else response = mode == 1 ? selected.popular(page, batch) : selected.latest(page);
        output.append(response.getHasNextPage() ? "P 1" : "P 0");
        for (SManga item : response.getMangas()) {
            output.append(' ').append(text(item.getUrl())).append(':').append(text(item.getTitle()));
            if (output.length() > 8000) throw new SecurityException();
        }
        return output.toString();
    }
}
