# Changelog

## [Unreleased]

### Changed

- Publish the fork's plugin package and update the Jellyfin catalog automatically when a matching version tag is pushed.
- Keep automatic updates enabled when installing a new release from the fork's catalog.

## [1.12.1.10] - 2026-12-09

### Added

- Index TMDB movie IDs so a translation service can add Chinese search titles to each movie without editing its Jellyfin metadata.
- Index original, English, and Chinese TMDB titles for TV series and anime, including newly added series.
- Fetch multilingual TMDB titles in the Jellyfin plugin for movies, TV series and anime. Existing title-worker caches can seed the plugin's cache during migration.
- Install and manually upgrade the fork through its Jellyfin plugin catalog.

### Fixed

- Match every term in Chinese title searches so unrelated titles sharing only the first part of the query are excluded.

[Unreleased]: https://github.com/charmmmz/jellyfin-plugin-meilisearch/compare/1.12.1.10...codex/multilingual-search-titles
[1.12.1.10]: https://github.com/charmmmz/jellyfin-plugin-meilisearch/compare/750955259f7e3896121236829da016540d4d4a4e...1.12.1.10
