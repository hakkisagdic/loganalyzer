---
title: Wiki Log
---

# Wiki Log

Append-only. Her satır bir yazma turu; en yenisi altta.

- [2026-08-21T15:54:59Z] INIT vault_path="docs/wiki" categories=concepts,entities,skills,references,synthesis,journal
- [2026-08-24T16:15:22Z] SETUP dirs_added=_meta files_added=README.md,_meta/taxonomy.md note="wiki-setup iskeleti zaten tamdı; _meta/ eksikti"
- [2026-08-24T16:15:22Z] INGEST source="CLAUDE.md,README.md,docs/graphify.md,docs/epic/f2-kapanis/index.md" pages_created=6 pages_updated=0
- [2026-08-24T17:05:00Z→18:40:00Z] DISTILL agents=5 batches="17:05(6), 17:30(7), 17:31(7), 17:45(7), 18:40(7)" pages_created=34 pages_total=40 sources="docs/epic/ (40+ dizin), CLAUDE.md, README.md, docs/ekran-goruntuleri/BENIOKU.md" note="beş ajan paralel damıttı; §9 gereği sayfalar belge başına değil, belgelerin arasından geçen karar/kavram başına yazıldı"
- [2026-08-24T17:50:00Z] GUARD files_added=tests/LogAnalyzer.UnitTests/WikiSourceDigest{,Tests,Stamper}.cs field_added=source_digest pages_stamped=40 exempt=5 note="bayatlama bekçisi; damgalayıcı ile bekçi aynı koşumda buluşamıyor"
- [2026-08-24T18:20:00Z] TIDY links_checked=313 links_broken_before=0 links_broken_after=0 orphans_before=2 orphans_after=0 links_added=4 files_rewritten=index.md,hot.md,log.md files_edited=README.md,skills/f3-eslesmeyen-kural-teshisi.md,concepts/olcum-sayi-kapsam-degil.md,skills/f1-deklaratif-parser-motoru.md,references/f2-kapanis.md source_digest=dokunulmadı
- [2026-10-19T00:00:00Z] RESTAMP pages_stamped=43 files_edited=projects/loganalyzer/loganalyzer.md note="d10673e ürün adı değişikliği 52 kaynağı bayatlattı; damgalı sürüm git geçmişinde bulunup ad değişikliği normalize edilerek karşılaştırıldı — 51 kaynakta fark yalnız ad değişikliği, README.md'de Lite bölümü ve yeni başlık var. README kaynaklı 4 sayfa okundu: f2-kapanis, graphify, paralel-ajan-koordinasyonu etkilenmedi (değişmeyen bölümleri kaynak gösteriyorlar); proje sayfasına Lite satırı eklendi."
- [2027-01-02T00:00:00Z] RESTAMP pages_stamped=4 files_edited=projects/loganalyzer/loganalyzer.md,skills/paralel-ajan-koordinasyonu.md note="README.md 9042ef3 ve d3bb154 ile değişti (b444e14..6e4c620); README kaynaklı 4 sayfa okundu: proje sayfasının Lite satırı 'sayaç ve ortalama süre' oldu, paralel-ajan-koordinasyonu'na kancanın hooks.privateScan adımı eklendi; f2-kapanis ve graphify etkilenmedi (değişmeyen bölümleri kaynak gösteriyorlar)."
