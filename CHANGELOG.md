# Changelog

## [Unreleased]

### Added

- Index TMDB movie IDs so a translation service can add Chinese search titles to each movie without editing its Jellyfin metadata.
- Index original, English, and Chinese TMDB titles for TV series and anime, including newly added series.
- Fetch multilingual TMDB titles in the Jellyfin plugin for movies, TV series and anime. Existing title-worker caches can seed the plugin's cache during migration.

### Fixed

- Match every term in Chinese title searches so unrelated titles sharing only the first part of the query are excluded.
