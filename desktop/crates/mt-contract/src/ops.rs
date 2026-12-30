// 由 `cargo xtask ops` 从 rust/lut-backend/src/operations 自动生成，勿手改。

pub mod names {
    // automation (37)
    pub const AUTOMATION_VALIDATE_ARGUMENTS: &str = "automation.validate_arguments";
    pub const AUTOMATION_PROTOCOL_PREPARE: &str = "automation.protocol.prepare";
    pub const AUTOMATION_PROTOCOL_VALIDATE_CALL: &str = "automation.protocol.validate_call";
    pub const AUTOMATION_PROTOCOL_HOST_ERROR: &str = "automation.protocol.host_error";
    pub const AUTOMATION_PROTOCOL_COMPLETE: &str = "automation.protocol.complete";
    pub const AUTOMATION_EXECUTOR_UNKNOWN: &str = "automation.executor.unknown";
    pub const AUTOMATION_EXECUTOR_CAUGHT: &str = "automation.executor.caught";
    pub const AUTOMATION_GET_INGEST_STATUS_PLAN: &str = "automation.get_ingest_status.plan";
    pub const AUTOMATION_GET_INGEST_STATUS_FINISH: &str = "automation.get_ingest_status.finish";
    pub const AUTOMATION_CONVERT_FORMAT_PLAN_ARGS: &str = "automation.convert_format.plan_args";
    pub const AUTOMATION_CONVERT_FORMAT_PLAN_RESULT: &str = "automation.convert_format.plan_result";
    pub const AUTOMATION_CONVERT_FORMAT_FINISH: &str = "automation.convert_format.finish";
    pub const AUTOMATION_SORT_MEDIA_PLAN: &str = "automation.sort_media.plan";
    pub const AUTOMATION_SORT_MEDIA_RECORD: &str = "automation.sort_media.record";
    pub const AUTOMATION_SORT_MEDIA_FINISH: &str = "automation.sort_media.finish";
    pub const AUTOMATION_UNDO_SORT_PLAN: &str = "automation.undo_sort.plan";
    pub const AUTOMATION_UNDO_SORT_UNAVAILABLE: &str = "automation.undo_sort.unavailable";
    pub const AUTOMATION_UNDO_SORT_RESULT_PLAN: &str = "automation.undo_sort.result_plan";
    pub const AUTOMATION_UNDO_SORT_FINISH: &str = "automation.undo_sort.finish";
    pub const AUTOMATION_PARSE_MEDIA_PLAN: &str = "automation.parse_media.plan";
    pub const AUTOMATION_PARSE_MEDIA_VALIDATE_URL: &str = "automation.parse_media.validate_url";
    pub const AUTOMATION_PARSE_MEDIA_EXCEPTION: &str = "automation.parse_media.exception";
    pub const AUTOMATION_PARSE_MEDIA_AFTER_PARSE: &str = "automation.parse_media.after_parse";
    pub const AUTOMATION_PARSE_MEDIA_FINISH: &str = "automation.parse_media.finish";
    pub const AUTOMATION_APPLY_WATERMARK_PLAN: &str = "automation.apply_watermark.plan";
    pub const AUTOMATION_APPLY_WATERMARK_PREPARE_EXPORT: &str =
        "automation.apply_watermark.prepare_export";
    pub const AUTOMATION_APPLY_WATERMARK_FINISH: &str = "automation.apply_watermark.finish";
    pub const AUTOMATION_CREATE_PHOTO_LAYOUT_PLAN: &str = "automation.create_photo_layout.plan";
    pub const AUTOMATION_CREATE_PHOTO_LAYOUT_IMPORT_FAILED: &str =
        "automation.create_photo_layout.import_failed";
    pub const AUTOMATION_CREATE_PHOTO_LAYOUT_OUTPUT_DIR: &str =
        "automation.create_photo_layout.output_dir";
    pub const AUTOMATION_CREATE_PHOTO_LAYOUT_FINISH: &str = "automation.create_photo_layout.finish";
    pub const AUTOMATION_SPLIT_LUT_PLAN: &str = "automation.split_lut.plan";
    pub const AUTOMATION_SPLIT_LUT_RESOLVE: &str = "automation.split_lut.resolve";
    pub const AUTOMATION_SPLIT_LUT_FINISH: &str = "automation.split_lut.finish";
    pub const AUTOMATION_CONVERT_TIMELINE_PLAN: &str = "automation.convert_timeline.plan";
    pub const AUTOMATION_CONVERT_TIMELINE_FINISH_LIST: &str =
        "automation.convert_timeline.finish_list";
    pub const AUTOMATION_CONVERT_TIMELINE_FINISH_CONVERT: &str =
        "automation.convert_timeline.finish_convert";
    // common (5)
    pub const COMMON_CACHE_READ: &str = "common.cache.read";
    pub const COMMON_CACHE_WRITE: &str = "common.cache.write";
    pub const COMMON_CACHE_CLEAR: &str = "common.cache.clear";
    pub const COMMON_TOOL_LOCATE: &str = "common.tool.locate";
    pub const COMMON_WAVEFORM_READ: &str = "common.waveform.read";
    // format (19)
    pub const FORMAT_CATALOG_CLASSIFY: &str = "format.catalog.classify";
    pub const FORMAT_CATALOG_TARGETS: &str = "format.catalog.targets";
    pub const FORMAT_CATALOG_DEFAULT: &str = "format.catalog.default";
    pub const FORMAT_CATALOG_TRANSCODE: &str = "format.catalog.transcode";
    pub const FORMAT_CATALOG_REMUX: &str = "format.catalog.remux";
    pub const FORMAT_CATALOG_VIDEOCODEC: &str = "format.catalog.videocodec";
    pub const FORMAT_CATALOG_AUDIOCODEC: &str = "format.catalog.audiocodec";
    pub const FORMAT_CATALOG_DISPLAY: &str = "format.catalog.display";
    pub const FORMAT_CATALOG_EXPAND: &str = "format.catalog.expand";
    pub const FORMAT_PATH_OUTPUTDIR: &str = "format.path.outputdir";
    pub const FORMAT_PATH_NORMALIZE: &str = "format.path.normalize";
    pub const FORMAT_PATH_RESOLVE: &str = "format.path.resolve";
    pub const FORMAT_PATH_TEMP: &str = "format.path.temp";
    pub const FORMAT_HISTORY_LOAD: &str = "format.history.load";
    pub const FORMAT_HISTORY_SAVE: &str = "format.history.save";
    pub const FORMAT_PROBE: &str = "format.probe";
    pub const FORMAT_PROBE_PARSE: &str = "format.probe.parse";
    pub const FORMAT_CONVERT: &str = "format.convert";
    pub const FORMAT_IMAGES_CONVERT: &str = "format.images.convert";
    // image (3)
    pub const WATERMARK_RENDER_BATCH: &str = "watermark.render.batch";
    pub const LAYOUT_EXPORT_BATCH: &str = "layout.export.batch";
    pub const IMAGE_CONVERT_BATCH: &str = "image.convert.batch";
    // ingest (21)
    pub const INGEST_TEMPLATE_RESOLVE: &str = "ingest.template.resolve";
    pub const INGEST_SUFFIX_SANITIZE: &str = "ingest.suffix.sanitize";
    pub const INGEST_SUFFIX_RESOLVE: &str = "ingest.suffix.resolve";
    pub const INGEST_SUFFIX_EXTRACTROOT: &str = "ingest.suffix.extractroot";
    pub const INGEST_SORT_READ: &str = "ingest.sort.read";
    pub const INGEST_VERIFY_FILE: &str = "ingest.verify.file";
    pub const INGEST_COPY_FILE: &str = "ingest.copy.file";
    pub const INGEST_SCAN: &str = "ingest.scan";
    pub const INGEST_LOCATIONS_REFRESH: &str = "ingest.locations.refresh";
    pub const INGEST_COPY_PARALLELISM: &str = "ingest.copy.parallelism";
    pub const INGEST_COPY_PLAN: &str = "ingest.copy.plan";
    pub const INGEST_RETRY_CHECK: &str = "ingest.retry.check";
    pub const INGEST_RETRY_CORRUPT: &str = "ingest.retry.corrupt";
    pub const INGEST_MANIFEST_WRITE: &str = "ingest.manifest.write";
    pub const INGEST_MANIFEST_LOAD: &str = "ingest.manifest.load";
    pub const INGEST_SESSION_MARK_UNFINISHED: &str = "ingest.session.mark_unfinished";
    pub const INGEST_LOCATIONS_BIND: &str = "ingest.locations.bind";
    pub const INGEST_LOCATIONS_RECOVER: &str = "ingest.locations.recover";
    pub const INGEST_COORDINATOR_AFFECTED: &str = "ingest.coordinator.affected";
    pub const INGEST_BATCH_PREPARE: &str = "ingest.batch.prepare";
    pub const INGEST_BATCH_APPLY: &str = "ingest.batch.apply";
    // lut (2)
    pub const LUT_PREVIEW_BATCH: &str = "lut.preview.batch";
    pub const LUT_PREVIEW_SAMPLE: &str = "lut.preview.sample";
    // lutcube (39)
    pub const LUTCUBE_CUBE_LOAD: &str = "lutcube.cube.load";
    pub const LUTCUBE_CUBE_TRYREADGRIDSIZE: &str = "lutcube.cube.tryreadgridsize";
    pub const LUTCUBE_CUBE_VALIDDOMAIN: &str = "lutcube.cube.validdomain";
    pub const LUTCUBE_BUILTIN_BUILD: &str = "lutcube.builtin.build";
    pub const LUTCUBE_BUILTIN_ENSURE: &str = "lutcube.builtin.ensure";
    pub const LUTCUBE_BUILTIN_MATCH: &str = "lutcube.builtin.match";
    pub const LUTCUBE_MAPPER_MAP: &str = "lutcube.mapper.map";
    pub const LUTCUBE_MAPPER_NORMALIZEMODE: &str = "lutcube.mapper.normalizemode";
    pub const LUTCUBE_SIZING_RESOLVE: &str = "lutcube.sizing.resolve";
    pub const LUTCUBE_SIZING_BUILDFILTER: &str = "lutcube.sizing.buildfilter";
    pub const LUTCUBE_SIZING_BUILDCONTAINFILTER: &str = "lutcube.sizing.buildcontainfilter";
    pub const LUTCUBE_SIZING_NORMALIZEFPS: &str = "lutcube.sizing.normalizefps";
    pub const LUTCUBE_DROP_CLASSIFY: &str = "lutcube.drop.classify";
    pub const LUTCUBE_DROP_PLAN: &str = "lutcube.drop.plan";
    pub const LUTCUBE_DIRCACHE_NORMALIZEROOT: &str = "lutcube.dircache.normalizeroot";
    pub const LUTCUBE_DIRCACHE_TRYSTAT: &str = "lutcube.dircache.trystat";
    pub const LUTCUBE_DIRCACHE_MATCHESFILE: &str = "lutcube.dircache.matchesfile";
    pub const LUTCUBE_DIRCACHE_LOAD: &str = "lutcube.dircache.load";
    pub const LUTCUBE_DIRCACHE_SAVE: &str = "lutcube.dircache.save";
    pub const LUTCUBE_DIRCACHE_CLEAR: &str = "lutcube.dircache.clear";
    pub const LUTCUBE_FRAME_CLAMP: &str = "lutcube.frame.clamp";
    pub const LUTCUBE_FRAME_DESCRIBE: &str = "lutcube.frame.describe";
    pub const LUTCUBE_FRAME_PLAN: &str = "lutcube.frame.plan";
    pub const LUTCUBE_FRAME_ARGUMENTS: &str = "lutcube.frame.arguments";
    pub const LUTCUBE_FRAME_ISVALIDPNG: &str = "lutcube.frame.isvalidpng";
    pub const LUTCUBE_FRAME_EXTRACT: &str = "lutcube.frame.extract";
    pub const LUTCUBE_RESAMPLER_PARSEGRID: &str = "lutcube.resampler.parsegrid";
    pub const LUTCUBE_RESAMPLER_VALIDATEOPTIONS: &str = "lutcube.resampler.validateoptions";
    pub const LUTCUBE_RESAMPLER_VALIDATELUT: &str = "lutcube.resampler.validatelut";
    pub const LUTCUBE_RESAMPLER_SAMPLENORMALIZED: &str = "lutcube.resampler.samplenormalized";
    pub const LUTCUBE_RESAMPLER_SAMPLE: &str = "lutcube.resampler.sample";
    pub const LUTCUBE_RESAMPLER_RESAMPLE: &str = "lutcube.resampler.resample";
    pub const LUTCUBE_RESAMPLER_WRITECUBE: &str = "lutcube.resampler.writecube";
    pub const LUTCUBE_RESAMPLER_VERIFY: &str = "lutcube.resampler.verify";
    pub const LUTCUBE_SPLIT_VALIDATE: &str = "lutcube.split.validate";
    pub const LUTCUBE_SPLIT_SUGGESTEDFILENAME: &str = "lutcube.split.suggestedfilename";
    pub const LUTCUBE_SPLIT_QUOTE: &str = "lutcube.split.quote";
    pub const LUTCUBE_SPLIT_TITLE: &str = "lutcube.split.title";
    pub const LUTCUBE_SPLIT_MODELABEL: &str = "lutcube.split.modelabel";
    // orient (28)
    pub const ORIENT_CONTAINER_CAN_PROBE: &str = "orient.container.can_probe";
    pub const ORIENT_CONTAINER_PROBE: &str = "orient.container.probe";
    pub const ORIENT_MATRIX_ORTHOGONAL: &str = "orient.matrix.orthogonal";
    pub const ORIENT_ROTATION_PREPARE: &str = "orient.rotation.prepare";
    pub const ORIENT_ROTATION_PREPARE_EXACT: &str = "orient.rotation.prepare_exact";
    pub const ORIENT_ROTATION_READ: &str = "orient.rotation.read";
    pub const ORIENT_ROTATION_IDENTITIES: &str = "orient.rotation.identities";
    pub const ORIENT_ROTATION_APPLY: &str = "orient.rotation.apply";
    pub const ORIENT_GPU_POLICY: &str = "orient.gpu.policy";
    pub const ORIENT_HARDWARE_DECODE_SUPPORTED: &str = "orient.hardware_decode.supported";
    pub const ORIENT_POLICY_DECODER_THREADS: &str = "orient.policy.decoder_threads";
    pub const ORIENT_DECIDE_FIRST: &str = "orient.decide.first";
    pub const ORIENT_DECIDE_VOTE: &str = "orient.decide.vote";
    pub const ORIENT_RESULT_UNAVAILABLE: &str = "orient.result.unavailable";
    pub const ORIENT_CACHE_OPEN: &str = "orient.cache.open";
    pub const ORIENT_CACHE_LOAD: &str = "orient.cache.load";
    pub const ORIENT_CACHE_TRY_GET: &str = "orient.cache.try_get";
    pub const ORIENT_CACHE_PUT: &str = "orient.cache.put";
    pub const ORIENT_CACHE_SNAPSHOT: &str = "orient.cache.snapshot";
    pub const ORIENT_CACHE_MARK_DIRTY: &str = "orient.cache.mark_dirty";
    pub const ORIENT_CACHE_CLEAR: &str = "orient.cache.clear";
    pub const ORIENT_CACHE_DESTROY: &str = "orient.cache.destroy";
    pub const ORIENT_CACHE_MODEL_STAMP: &str = "orient.cache.model_stamp";
    pub const ORIENT_SAFETY_RENAME_IDENTITY: &str = "orient.safety.rename_identity";
    pub const ORIENT_SAFETY_VALIDATE_INDEPENDENT: &str = "orient.safety.validate_independent";
    pub const ORIENT_SAFETY_VALIDATE_REMOVAL: &str = "orient.safety.validate_removal";
    pub const ORIENT_SAFETY_PREPARE_DECISION: &str = "orient.safety.prepare_decision";
    pub const ORIENT_SAFETY_ISOLATED_RESOURCE: &str = "orient.safety.isolated_resource";
    // parser (34)
    pub const PARSER_MODELS_TARGETSSUMMARY: &str = "parser.models.targetssummary";
    pub const PARSER_MODELS_LAYOUT: &str = "parser.models.layout";
    pub const PARSER_MODELS_HISTORYDISPLAY: &str = "parser.models.historydisplay";
    pub const PARSER_MODELS_MEDIADISPLAY: &str = "parser.models.mediadisplay";
    pub const PARSER_MODELS_ORDERPATHS: &str = "parser.models.orderpaths";
    pub const PARSER_MODELS_AUTHSAVEERROR: &str = "parser.models.authsaveerror";
    pub const PARSER_MODELS_CREDENTIALSERROR: &str = "parser.models.credentialserror";
    pub const PARSER_MODELS_FALLBACKNOTICE: &str = "parser.models.fallbacknotice";
    pub const PARSER_API_ENVELOPE: &str = "parser.api.envelope";
    pub const PARSER_API_TRANSIENTENVELOPE: &str = "parser.api.transientenvelope";
    pub const PARSER_API_FORMATERROR: &str = "parser.api.formaterror";
    pub const PARSER_LINKS_EXTRACT: &str = "parser.links.extract";
    pub const PARSER_LINKS_ISWEB: &str = "parser.links.isweb";
    pub const PARSER_SOURCE_NORMALIZE: &str = "parser.source.normalize";
    pub const PARSER_SOURCE_ISWECHATURL: &str = "parser.source.iswechaturl";
    pub const PARSER_RESPONSE_PARSE: &str = "parser.response.parse";
    pub const PARSER_RESPONSE_FALLBACKMAP: &str = "parser.response.fallbackmap";
    pub const PARSER_RESPONSE_ISVALIDCOVER: &str = "parser.response.isvalidcover";
    pub const PARSER_RESPONSE_COLLECTVIDEOURLS: &str = "parser.response.collectvideourls";
    pub const PARSER_VIDEOJSON_PARSE: &str = "parser.videojson.parse";
    pub const PARSER_THUMB_INSPECT: &str = "parser.thumb.inspect";
    pub const PARSER_THUMB_FORMATBYTES: &str = "parser.thumb.formatbytes";
    pub const PARSER_THUMB_PRIMARYCOVER: &str = "parser.thumb.primarycover";
    pub const PARSER_THUMB_CACHEKEY: &str = "parser.thumb.cachekey";
    pub const PARSER_CLI_EXTRACTJSON: &str = "parser.cli.extractjson";
    pub const PARSER_CLI_FORMATERROR: &str = "parser.cli.formaterror";
    pub const PARSER_DOWNLOAD_REFERER: &str = "parser.download.referer";
    pub const PARSER_DOWNLOAD_PROXYURI: &str = "parser.download.proxyuri";
    pub const PARSER_DOWNLOAD_FINALEXTENSION: &str = "parser.download.finalextension";
    pub const PARSER_DOWNLOAD_SANITIZEFILENAME: &str = "parser.download.sanitizefilename";
    pub const PARSER_DOWNLOAD_SAFEKEY: &str = "parser.download.safekey";
    pub const PARSER_DOWNLOAD_BASENAME: &str = "parser.download.basename";
    pub const PARSER_DOWNLOAD_FORMATERROR: &str = "parser.download.formaterror";
    pub const PARSER_DOWNLOAD_SAFEHOST: &str = "parser.download.safehost";
    // photo (65)
    pub const PHOTO_LAYOUT_VALIDATE: &str = "photo.layout.validate";
    pub const PHOTO_LAYOUT_RESOLVE_GRID: &str = "photo.layout.resolve-grid";
    pub const PHOTO_LAYOUT_COMPUTE: &str = "photo.layout.compute";
    pub const PHOTO_LAYOUT_CROP: &str = "photo.layout.crop";
    pub const PHOTO_LAYOUT_SCALE: &str = "photo.layout.scale";
    pub const PHOTO_LAYOUT_NORMALIZE_ROTATION: &str = "photo.layout.normalize-rotation";
    pub const PHOTO_LAYOUT_COPY_FOR_EXPORT: &str = "photo.layout.copy-for-export";
    pub const PHOTO_LAYOUT_GROUPS: &str = "photo.layout.groups";
    pub const PHOTO_LAYOUT_BOUNDS_OF: &str = "photo.layout.bounds-of";
    pub const PHOTO_LAYOUT_TOUCHING: &str = "photo.layout.touching";
    pub const PHOTO_LAYOUT_FIND_SNAP: &str = "photo.layout.find-snap";
    pub const PHOTO_LAYOUT_FIND_GROUP_SNAP: &str = "photo.layout.find-group-snap";
    pub const PHOTO_LAYOUT_FIND_INSERTION: &str = "photo.layout.find-insertion";
    pub const PHOTO_LAYOUT_SETTINGS_MAX_BYTES: &str = "photo.layout.settings.max-bytes";
    pub const PHOTO_LAYOUT_SETTINGS_NORMALIZE: &str = "photo.layout.settings.normalize";
    pub const PHOTO_LAYOUT_WORKSPACE_IMPORT_SUMMARY: &str = "photo.layout.workspace.import-summary";
    pub const PHOTO_LAYOUT_WORKSPACE_OUTPUT_DIRECTORY: &str =
        "photo.layout.workspace.output-directory";
    pub const PHOTO_LAYOUT_WORKSPACE_PRINT_HINT: &str = "photo.layout.workspace.print-hint";
    pub const PHOTO_LAYOUT_WORKSPACE_GRID_DIMENSION: &str = "photo.layout.workspace.grid-dimension";
    pub const PHOTO_LAYOUT_WORKSPACE_MOVE_INDEX: &str = "photo.layout.workspace.move-index";
    pub const PHOTO_LAYOUT_WORKSPACE_IMPORT_PLAN: &str = "photo.layout.workspace.import-plan";
    pub const PHOTO_LAYOUT_WORKSPACE_CAPTURE_UNDO: &str = "photo.layout.workspace.capture-undo";
    pub const PHOTO_LAYOUT_WORKSPACE_RECORD_UNDO: &str = "photo.layout.workspace.record-undo";
    pub const PHOTO_LAYOUT_WORKSPACE_APPLY_HISTORY: &str = "photo.layout.workspace.apply-history";
    pub const PHOTO_LAYOUT_WORKSPACE_PREPARE_EXPORT: &str = "photo.layout.workspace.prepare-export";
    pub const PHOTO_LAYOUT_WATERMARK_NORMALIZE: &str = "photo.layout.watermark.normalize";
    pub const PHOTO_LAYOUT_WATERMARK_SOURCES: &str = "photo.layout.watermark.sources";
    pub const PHOTO_LAYOUT_JSON_READ: &str = "photo.layout.json.read";
    pub const PHOTO_LAYOUT_JSON_SAVE: &str = "photo.layout.json.save";
    pub const PHOTO_LAYOUT_STATE_PATHS: &str = "photo.layout.state.paths";
    pub const PHOTO_LAYOUT_STATE_LOAD_LAYOUT: &str = "photo.layout.state.load-layout";
    pub const PHOTO_LAYOUT_STATE_LOAD_PHOTOS: &str = "photo.layout.state.load-photos";
    pub const PHOTO_LAYOUT_STATE_LOAD_WATERMARK: &str = "photo.layout.state.load-watermark";
    pub const PHOTO_LAYOUT_STATE_LOAD_EXPORT_SETTINGS: &str =
        "photo.layout.state.load-export-settings";
    pub const PHOTO_LAYOUT_STATE_SAVE_CANVAS: &str = "photo.layout.state.save-canvas";
    pub const PHOTO_LAYOUT_STATE_SAVE_WATERMARK: &str = "photo.layout.state.save-watermark";
    pub const PHOTO_LAYOUT_STATE_SAVE_EXPORT_SETTINGS: &str =
        "photo.layout.state.save-export-settings";
    pub const PHOTO_LAYOUT_WORKFLOW_BEGIN: &str = "photo.layout.workflow.begin";
    pub const PHOTO_LAYOUT_WORKFLOW_PLAN_PATHS: &str = "photo.layout.workflow.plan-paths";
    pub const PHOTO_LAYOUT_WORKFLOW_PUBLISH: &str = "photo.layout.workflow.publish";
    pub const PHOTO_LAYOUT_WORKFLOW_CLEANUP: &str = "photo.layout.workflow.cleanup";
    pub const PHOTO_WATERMARK_LAYOUT_CALCULATE: &str = "photo.watermark.layout.calculate";
    pub const PHOTO_WATERMARK_LAYOUT_DRAG: &str = "photo.watermark.layout.drag";
    pub const PHOTO_WATERMARK_PLACEMENT_NORMALIZE: &str = "photo.watermark.placement.normalize";
    pub const PHOTO_WATERMARK_SLOT_NORMALIZE: &str = "photo.watermark.slot.normalize";
    pub const PHOTO_WATERMARK_PRESET_NORMALIZE: &str = "photo.watermark.preset.normalize";
    pub const PHOTO_WATERMARK_OPTIONS_NORMALIZE: &str = "photo.watermark.options.normalize";
    pub const PHOTO_WATERMARK_PRESET_VALID_NAME: &str = "photo.watermark.preset.valid-name";
    pub const PHOTO_WATERMARK_PRESET_FOLDER: &str = "photo.watermark.preset.folder";
    pub const PHOTO_WATERMARK_PRESET_FILE_PATH: &str = "photo.watermark.preset.file-path";
    pub const PHOTO_WATERMARK_PRESET_READY: &str = "photo.watermark.preset.ready";
    pub const PHOTO_WATERMARK_PRESET_SELECT_VALIDATE: &str =
        "photo.watermark.preset.select-validate";
    pub const PHOTO_WATERMARK_PRESET_SLOT_SELECTED: &str = "photo.watermark.preset.slot-selected";
    pub const PHOTO_WATERMARK_PRESET_CACHE_PLAN: &str = "photo.watermark.preset.cache-plan";
    pub const PHOTO_WATERMARK_PRESET_IMPORT_BEGIN: &str = "photo.watermark.preset.import-begin";
    pub const PHOTO_WATERMARK_PRESET_IMPORT_COMMIT: &str = "photo.watermark.preset.import-commit";
    pub const PHOTO_WATERMARK_PRESET_IMPORT_CLEANUP: &str = "photo.watermark.preset.import-cleanup";
    pub const PHOTO_WATERMARK_PRESET_REMOVE_CACHE: &str = "photo.watermark.preset.remove-cache";
    pub const PHOTO_WATERMARK_OUTPUT_EXPAND: &str = "photo.watermark.output.expand";
    pub const PHOTO_WATERMARK_OUTPUT_DESTINATION: &str = "photo.watermark.output.destination";
    pub const PHOTO_WATERMARK_OUTPUT_PUBLISH: &str = "photo.watermark.output.publish";
    pub const PHOTO_WATERMARK_OUTPUT_EXPORT_PLAN: &str = "photo.watermark.output.export-plan";
    pub const PHOTO_WATERMARK_OUTPUT_APPLY_OUTCOMES: &str = "photo.watermark.output.apply-outcomes";
    pub const PHOTO_WATERMARK_OUTPUT_PUBLISH_PLANNED: &str =
        "photo.watermark.output.publish-planned";
    pub const PHOTO_WATERMARK_OUTPUT_CLEANUP: &str = "photo.watermark.output.cleanup";
    // player (17)
    pub const PLAYER_MPV_PROBE: &str = "player.mpv.probe";
    pub const PLAYER_MPV_OPEN: &str = "player.mpv.open";
    pub const PLAYER_MPV_RENDER: &str = "player.mpv.render";
    pub const PLAYER_MPV_PAUSE: &str = "player.mpv.pause";
    pub const PLAYER_MPV_SEEK: &str = "player.mpv.seek";
    pub const PLAYER_MPV_WAIT: &str = "player.mpv.wait";
    pub const PLAYER_MPV_PROPERTY: &str = "player.mpv.property";
    pub const PLAYER_MPV_POSITION: &str = "player.mpv.position";
    pub const PLAYER_VIDEO_PROBE: &str = "player.video.probe";
    pub const PLAYER_VIDEO_OPEN: &str = "player.video.open";
    pub const PLAYER_VIDEO_NEXT: &str = "player.video.next";
    pub const PLAYER_VIDEO_AUDIO_CLOCK: &str = "player.video.audio_clock";
    pub const PLAYER_AUDIO_START: &str = "player.audio.start";
    pub const PLAYER_AUDIO_POLL: &str = "player.audio.poll";
    pub const PLAYER_AUDIO_STATE: &str = "player.audio.state";
    pub const PLAYER_AUDIO_CANCEL: &str = "player.audio.cancel";
    pub const PLAYER_CLOSE: &str = "player.close";
    // resolve (15)
    pub const RESOLVE_TIMELINE_PROJECTFPS: &str = "resolve.timeline.projectfps";
    pub const RESOLVE_TIMELINE_ISEMPTYTRACK: &str = "resolve.timeline.isemptytrack";
    pub const RESOLVE_TIMELINE_PARSE: &str = "resolve.timeline.parse";
    pub const RESOLVE_DISCOVERY_SCAN: &str = "resolve.discovery.scan";
    pub const RESOLVE_CACHE_NORMALIZEROOT: &str = "resolve.cache.normalizeroot";
    pub const RESOLVE_CACHE_NORMALIZEKEY: &str = "resolve.cache.normalizekey";
    pub const RESOLVE_CACHE_TRYSTAT: &str = "resolve.cache.trystat";
    pub const RESOLVE_CACHE_MATCHESFILE: &str = "resolve.cache.matchesfile";
    pub const RESOLVE_CACHE_CAPTURESTAMPS: &str = "resolve.cache.capturestamps";
    pub const RESOLVE_CACHE_DIRSUNCHANGED: &str = "resolve.cache.dirsunchanged";
    pub const RESOLVE_CACHE_BUILDSEGMENTS: &str = "resolve.cache.buildsegments";
    pub const RESOLVE_CACHE_BUILDENTRY: &str = "resolve.cache.buildentry";
    pub const RESOLVE_CONVERTER_EXPORT: &str = "resolve.converter.export";
    pub const RESOLVE_PATCHER_PATCH: &str = "resolve.patcher.patch";
    pub const RESOLVE_CONVERSION_RUN: &str = "resolve.conversion.run";
    // settings (30)
    pub const SETTINGS_NORMALIZE: &str = "settings.normalize";
    pub const SETTINGS_STORE_READ: &str = "settings.store.read";
    pub const SETTINGS_STORE_COMMIT: &str = "settings.store.commit";
    pub const SETTINGS_MERGE: &str = "settings.merge";
    pub const SETTINGS_TOOL_RESOLVEMPVPATH: &str = "settings.tool.resolvempvpath";
    pub const SETTINGS_TOOL_NORMALIZEMPVPATH: &str = "settings.tool.normalizempvpath";
    pub const SETTINGS_TOOL_SAVEMPV: &str = "settings.tool.savempv";
    pub const SETTINGS_ACCENT_TRYNORMALIZE: &str = "settings.accent.trynormalize";
    pub const SETTINGS_ACCENT_NORMALIZE: &str = "settings.accent.normalize";
    pub const SETTINGS_ACCENT_RGB: &str = "settings.accent.rgb";
    pub const SETTINGS_SHELL_ISAUTOSTART: &str = "settings.shell.isautostart";
    pub const SETTINGS_SHELL_STARTHIDDEN: &str = "settings.shell.starthidden";
    pub const SETTINGS_SHELL_CLOSETOTRAY: &str = "settings.shell.closetotray";
    pub const SETTINGS_FONT_NORMALIZE: &str = "settings.font.normalize";
    pub const SETTINGS_LEGACY_PLAN: &str = "settings.legacy.plan";
    pub const SETTINGS_LEGACY_IMPORT: &str = "settings.legacy.import";
    pub const SETTINGS_HOME_CONSOLIDATE: &str = "settings.home.consolidate";
    pub const SETTINGS_BACKUP_EXPORT: &str = "settings.backup.export";
    pub const SETTINGS_BACKUP_PREPAREIMPORT: &str = "settings.backup.prepareimport";
    pub const SETTINGS_BACKUP_APPLYIMPORT: &str = "settings.backup.applyimport";
    pub const SETTINGS_BACKUP_RESTORE: &str = "settings.backup.restore";
    pub const SETTINGS_BACKUP_FINALIZEIMPORT: &str = "settings.backup.finalizeimport";
    pub const SETTINGS_BACKUP_CANROLLBACK: &str = "settings.backup.canrollback";
    pub const SETTINGS_BACKUP_ROLLBACK: &str = "settings.backup.rollback";
    pub const SETTINGS_BACKUP_FINDINVALIDPATHS: &str = "settings.backup.findinvalidpaths";
    pub const SETTINGS_STARTUP_BUILDTASKNAME: &str = "settings.startup.buildtaskname";
    pub const SETTINGS_STARTUP_CREATETASKXML: &str = "settings.startup.createtaskxml";
    pub const SETTINGS_STARTUP_MATCHESTASK: &str = "settings.startup.matchestask";
    pub const SETTINGS_STARTUP_ISLEGACYCOMMAND: &str = "settings.startup.islegacycommand";
    pub const SETTINGS_STARTUP_VALIDATELEGACYTASK: &str = "settings.startup.validatelegacytask";
    // sorter (8)
    pub const SORTER_ENUMERATE: &str = "sorter.enumerate";
    pub const SORTER_PROBE_BATCH: &str = "sorter.probe.batch";
    pub const SORTER_DURATION_BATCH: &str = "sorter.duration.batch";
    pub const SORTER_FRAMES_BATCH: &str = "sorter.frames.batch";
    pub const SORTER_ONNX_OPEN: &str = "sorter.onnx.open";
    pub const SORTER_ONNX_BATCH: &str = "sorter.onnx.batch";
    pub const SORTER_ONNX_SOFTMAX: &str = "sorter.onnx.softmax";
    pub const SORTER_ONNX_CLOSE: &str = "sorter.onnx.close";
    // sortplan (29)
    pub const SORTPLAN_NAMING_NORMALIZE: &str = "sortplan.naming.normalize";
    pub const SORTPLAN_CACHE_MATCH: &str = "sortplan.cache.match";
    pub const SORTPLAN_CACHE_VALIDATE: &str = "sortplan.cache.validate";
    pub const SORTPLAN_EXTENSION_IS_CATEGORY_FOLDER: &str = "sortplan.extension.is_category_folder";
    pub const SORTPLAN_EXTENSION_DESCRIBE: &str = "sortplan.extension.describe";
    pub const SORTPLAN_EXTENSION_OUTCOME: &str = "sortplan.extension.outcome";
    pub const SORTPLAN_EXTENSION_PREVIEW: &str = "sortplan.extension.preview";
    pub const SORTPLAN_EXTENSION_FINISH: &str = "sortplan.extension.finish";
    pub const SORTPLAN_ORIENTATION_GROUP: &str = "sortplan.orientation.group";
    pub const SORTPLAN_ORIENTATION_ACCEPTS: &str = "sortplan.orientation.accepts";
    pub const SORTPLAN_ORIENTATION_INHERITED: &str = "sortplan.orientation.inherited";
    pub const SORTPLAN_ORIENTATION_VISUAL: &str = "sortplan.orientation.visual";
    pub const SORTPLAN_ORIENTATION_CACHE_VALID: &str = "sortplan.orientation.cache.valid";
    pub const SORTPLAN_ORIENTATION_PLAN: &str = "sortplan.orientation.plan";
    pub const SORTPLAN_ORIENTATION_COPY_PLAN: &str = "sortplan.orientation.copy.plan";
    pub const SORTPLAN_ORIENTATION_COPY_RENAMED: &str = "sortplan.orientation.copy.renamed";
    pub const SORTPLAN_ORIENTATION_COPY_COPIED: &str = "sortplan.orientation.copy.copied";
    pub const SORTPLAN_ORIENTATION_EXISTING: &str = "sortplan.orientation.existing";
    pub const SORTPLAN_ORIENTATION_ARCHIVE_DECIDE: &str = "sortplan.orientation.archive.decide";
    pub const SORTPLAN_ORIENTATION_ARCHIVE_RESULT: &str = "sortplan.orientation.archive.result";
    pub const SORTPLAN_ORIENTATION_ROTATION_PREPARE: &str = "sortplan.orientation.rotation.prepare";
    pub const SORTPLAN_ORIENTATION_ROTATION_FAILED: &str = "sortplan.orientation.rotation.failed";
    pub const SORTPLAN_ORIENTATION_ROTATION_APPLIED: &str = "sortplan.orientation.rotation.applied";
    pub const SORTPLAN_ORIENTATION_VERIFY: &str = "sortplan.orientation.verify";
    pub const SORTPLAN_ORIENTATION_DELETE_DECIDE: &str = "sortplan.orientation.delete.decide";
    pub const SORTPLAN_ORIENTATION_DELETE_RESULT: &str = "sortplan.orientation.delete.result";
    pub const SORTPLAN_ORIENTATION_COMPLETE: &str = "sortplan.orientation.complete";
    pub const SORTPLAN_REPORT_EXTENSION: &str = "sortplan.report.extension";
    pub const SORTPLAN_REPORT_ORIENTATION: &str = "sortplan.report.orientation";
    // sortstate (64)
    pub const SORTSTATE_NAMING_BASE_NAME: &str = "sortstate.naming.base_name";
    pub const SORTSTATE_NAMING_CATEGORY_FOLDER_NAME: &str = "sortstate.naming.category_folder_name";
    pub const SORTSTATE_NAMING_CATEGORY_FOLDER_SUFFIX: &str =
        "sortstate.naming.category_folder_suffix";
    pub const SORTSTATE_NAMING_EXTENSION_FOLDER_NAME: &str =
        "sortstate.naming.extension_folder_name";
    pub const SORTSTATE_NAMING_IS_VIDEO_BUCKET_SUFFIX: &str =
        "sortstate.naming.is_video_bucket_suffix";
    pub const SORTSTATE_NAMING_NORMALIZE_FOLDER_NAME: &str =
        "sortstate.naming.normalize_folder_name";
    pub const SORTSTATE_NAMING_NORMALIZE_ORIENTATION_FOLDER_NAMES: &str =
        "sortstate.naming.normalize_orientation_folder_names";
    pub const SORTSTATE_NAMING_COERCE_FOLDER_NAME: &str = "sortstate.naming.coerce_folder_name";
    pub const SORTSTATE_NAMING_TRY_NORMALIZE_FOLDER_NAME: &str =
        "sortstate.naming.try_normalize_folder_name";
    pub const SORTSTATE_PATHS_IS_VALID_OVERRIDE: &str = "sortstate.paths.is_valid_override";
    pub const SORTSTATE_PATHS_STATE_ROOT: &str = "sortstate.paths.state_root";
    pub const SORTSTATE_PATHS_NORMALIZE_ROOT: &str = "sortstate.paths.normalize_root";
    pub const SORTSTATE_PATHS_ROOT_KEY: &str = "sortstate.paths.root_key";
    pub const SORTSTATE_PATHS_FOR_ROOT: &str = "sortstate.paths.for_root";
    pub const SORTSTATE_PATHS_STATE_DIRECTORY: &str = "sortstate.paths.state_directory";
    pub const SORTSTATE_PATHS_REPORT_ROOT: &str = "sortstate.paths.report_root";
    pub const SORTSTATE_PATHS_REPORT_FOR_DATE: &str = "sortstate.paths.report_for_date";
    pub const SORTSTATE_PATHS_REPORT_TODAY: &str = "sortstate.paths.report_today";
    pub const SORTSTATE_PATHS_REPORT_ENSURE_TODAY: &str = "sortstate.paths.report_ensure_today";
    pub const SORTSTATE_PATHS_REPORT_ENSURE_DIRECTORY: &str =
        "sortstate.paths.report_ensure_directory";
    pub const SORTSTATE_PATHS_REPORT_NEW_PATH: &str = "sortstate.paths.report_new_path";
    pub const SORTSTATE_PATHS_REPORT_CHECK: &str = "sortstate.paths.report_check";
    pub const SORTSTATE_PATHS_ABSOLUTE_PATH: &str = "sortstate.paths.absolute_path";
    pub const SORTSTATE_PATHS_SAME_PATH: &str = "sortstate.paths.same_path";
    pub const SORTSTATE_PATHS_CANONICAL_ROOT: &str = "sortstate.paths.canonical_root";
    pub const SORTSTATE_PATHS_CHECK_PATH: &str = "sortstate.paths.check_path";
    pub const SORTSTATE_PATHS_CHECK_STATE_PATH: &str = "sortstate.paths.check_state_path";
    pub const SORTSTATE_PATHS_REQUIRE_ABSENT: &str = "sortstate.paths.require_absent";
    pub const SORTSTATE_PATHS_READ_IDENTITY: &str = "sortstate.paths.read_identity";
    pub const SORTSTATE_PATHS_READ_IDENTITY_OR_ABSENT: &str =
        "sortstate.paths.read_identity_or_absent";
    pub const SORTSTATE_PATHS_REQUIRE_IDENTITY: &str = "sortstate.paths.require_identity";
    pub const SORTSTATE_PATHS_REQUIRE_SOURCE_IDENTITY: &str =
        "sortstate.paths.require_source_identity";
    pub const SORTSTATE_PATHS_RESOLVE_LOCATION: &str = "sortstate.paths.resolve_location";
    pub const SORTSTATE_PATHS_LOCK_TARGET: &str = "sortstate.paths.lock_target";
    pub const SORTSTATE_MIGRATION_TRY_MIGRATE: &str = "sortstate.migration.try_migrate";
    pub const SORTSTATE_MANIFEST_CREATE: &str = "sortstate.manifest.create";
    pub const SORTSTATE_MANIFEST_ROOT: &str = "sortstate.manifest.root";
    pub const SORTSTATE_MANIFEST_HAS_PENDING: &str = "sortstate.manifest.has_pending";
    pub const SORTSTATE_MANIFEST_ENSURE_WRITABLE: &str = "sortstate.manifest.ensure_writable";
    pub const SORTSTATE_MANIFEST_CHECK_PATHS: &str = "sortstate.manifest.check_paths";
    pub const SORTSTATE_MANIFEST_BEGIN: &str = "sortstate.manifest.begin";
    pub const SORTSTATE_MANIFEST_BEGIN_ROTATION: &str = "sortstate.manifest.begin_rotation";
    pub const SORTSTATE_MANIFEST_MARK: &str = "sortstate.manifest.mark";
    pub const SORTSTATE_MANIFEST_COMMIT_REMOVAL_BEGIN: &str =
        "sortstate.manifest.commit_removal_begin";
    pub const SORTSTATE_MANIFEST_APPLY: &str = "sortstate.manifest.apply";
    pub const SORTSTATE_MANIFEST_TRANSFORMED_PREPARE: &str =
        "sortstate.manifest.transformed_prepare";
    pub const SORTSTATE_MANIFEST_TRANSFORMED_COMMIT: &str = "sortstate.manifest.transformed_commit";
    pub const SORTSTATE_MANIFEST_TRANSFORMED_FAIL: &str = "sortstate.manifest.transformed_fail";
    pub const SORTSTATE_MANIFEST_TRANSFORMED_CLEANUP: &str =
        "sortstate.manifest.transformed_cleanup";
    pub const SORTSTATE_MANIFEST_RELOAD: &str = "sortstate.manifest.reload";
    pub const SORTSTATE_MANIFEST_FINISH: &str = "sortstate.manifest.finish";
    pub const SORTSTATE_MANIFEST_DISPOSE: &str = "sortstate.manifest.dispose";
    pub const SORTSTATE_STORE_LOAD: &str = "sortstate.store.load";
    pub const SORTSTATE_STORE_SAVE: &str = "sortstate.store.save";
    pub const SORTSTATE_STORE_RESOLVE_LOCATION: &str = "sortstate.store.resolve_location";
    pub const SORTSTATE_UNDO_CAN: &str = "sortstate.undo.can";
    pub const SORTSTATE_UNDO_BEGIN: &str = "sortstate.undo.begin";
    pub const SORTSTATE_UNDO_ADVANCE: &str = "sortstate.undo.advance";
    pub const SORTSTATE_UNDO_FAIL: &str = "sortstate.undo.fail";
    pub const SORTSTATE_UNDO_FIND_LATEST_MANIFEST: &str = "sortstate.undo.find_latest_manifest";
    pub const SORTSTATE_EXTENSION_BEGIN_PREPARE: &str = "sortstate.extension.begin_prepare";
    pub const SORTSTATE_EXTENSION_SAVE_BUILD: &str = "sortstate.extension.save_build";
    pub const SORTSTATE_EXTENSION_CAN: &str = "sortstate.extension.can";
    pub const SORTSTATE_EXTENSION_UNDO: &str = "sortstate.extension.undo";
    // thumb (5)
    pub const MEDIA_PROBE_BATCH: &str = "media.probe.batch";
    pub const MEDIA_KEYFRAME_BATCH: &str = "media.keyframe.batch";
    pub const MEDIA_FRAME_BATCH: &str = "media.frame.batch";
    pub const THUMBNAIL_IMAGE_BATCH: &str = "thumbnail.image.batch";
    pub const THUMBNAIL_VIDEO_BATCH: &str = "thumbnail.video.batch";
    // tools (15)
    pub const TOOLS_CATALOG_LOAD: &str = "tools.catalog.load";
    pub const TOOLS_CATALOG_GET: &str = "tools.catalog.get";
    pub const TOOLS_CACHE_FIND: &str = "tools.cache.find";
    pub const TOOLS_LOCATE_LOCAL: &str = "tools.locate.local";
    pub const TOOLS_LOCATE_FOLDER: &str = "tools.locate.folder";
    pub const TOOLS_LOCATE_FIND: &str = "tools.locate.find";
    pub const TOOLS_VALIDATE_START: &str = "tools.validate.start";
    pub const TOOLS_VALIDATE_FINISH: &str = "tools.validate.finish";
    pub const TOOLS_INSTALL_BEGIN: &str = "tools.install.begin";
    pub const TOOLS_INSTALL_PACKAGE: &str = "tools.install.package";
    pub const TOOLS_INSTALL_COMMIT: &str = "tools.install.commit";
    pub const TOOLS_INSTALL_CLEANUP: &str = "tools.install.cleanup";
    pub const TOOLS_INSTALL_RANGE_HEAD: &str = "tools.install.range-head";
    pub const TOOLS_INSTALL_RANGE_ACCEPT: &str = "tools.install.range-accept";
    pub const TOOLS_VERSION_LATEST: &str = "tools.version.latest";
    // updateio (32)
    pub const UPDATES_IO_VERSION_ERROR: &str = "updates.io.version.error";
    pub const UPDATES_IO_CACHE_CLEANUP_VERSIONS: &str = "updates.io.cache.cleanup.versions";
    pub const UPDATES_IO_CACHE_CLEANUP_RUNS: &str = "updates.io.cache.cleanup.runs";
    pub const UPDATES_IO_CACHE_CLEAN_CHECK: &str = "updates.io.cache.clean.check";
    pub const UPDATES_IO_CACHE_CLEAN_FAILURE: &str = "updates.io.cache.clean.failure";
    pub const UPDATES_IO_CACHE_RUN_LAYOUT: &str = "updates.io.cache.run.layout";
    pub const UPDATES_IO_STAGE_DIRECTORY: &str = "updates.io.stage.directory";
    pub const UPDATES_IO_STAGE_COUNT: &str = "updates.io.stage.count";
    pub const UPDATES_IO_STAGE_PLAN: &str = "updates.io.stage.plan";
    pub const UPDATES_IO_STAGE_VERIFY: &str = "updates.io.stage.verify";
    pub const UPDATES_IO_LAUNCH_PLAN: &str = "updates.io.launch.plan";
    pub const UPDATES_IO_SERVICE_CHECK_START: &str = "updates.io.service.check.start";
    pub const UPDATES_IO_SERVICE_CHECK_FINISH: &str = "updates.io.service.check.finish";
    pub const UPDATES_IO_SERVICE_CHECK_CANCEL: &str = "updates.io.service.check.cancel";
    pub const UPDATES_IO_SERVICE_MARK_SKIPPED: &str = "updates.io.service.mark_skipped";
    pub const UPDATES_IO_SERVICE_DOWNLOAD_START: &str = "updates.io.service.download.start";
    pub const UPDATES_IO_SERVICE_DOWNLOAD_PROGRESS: &str = "updates.io.service.download.progress";
    pub const UPDATES_IO_SERVICE_DOWNLOAD_VERIFYING: &str = "updates.io.service.download.verifying";
    pub const UPDATES_IO_SERVICE_DOWNLOAD_READY: &str = "updates.io.service.download.ready";
    pub const UPDATES_IO_SERVICE_DOWNLOAD_CANCEL: &str = "updates.io.service.download.cancel";
    pub const UPDATES_IO_SERVICE_ERROR_DESCRIBE: &str = "updates.io.service.error.describe";
    pub const UPDATES_IO_SOURCE_POLICY: &str = "updates.io.source.policy";
    pub const UPDATES_IO_SOURCE_CANDIDATE_ERROR: &str = "updates.io.source.candidate_error";
    pub const UPDATES_IO_SOURCE_REQUEST_PLAN: &str = "updates.io.source.request.plan";
    pub const UPDATES_IO_SOURCE_URI_CHECK: &str = "updates.io.source.uri.check";
    pub const UPDATES_IO_SOURCE_RESPONSE_STATUS: &str = "updates.io.source.response.status";
    pub const UPDATES_IO_DOWNLOAD_LIMITS: &str = "updates.io.download.limits";
    pub const UPDATES_IO_DOWNLOAD_RESUME: &str = "updates.io.download.resume";
    pub const UPDATES_IO_DOWNLOAD_TRANSFER: &str = "updates.io.download.transfer";
    pub const UPDATES_IO_DOWNLOAD_ANNOUNCED: &str = "updates.io.download.announced";
    pub const UPDATES_IO_DOWNLOAD_COMPLETE: &str = "updates.io.download.complete";
    pub const UPDATES_IO_DOWNLOAD_RETRY: &str = "updates.io.download.retry";
    // updates (13)
    pub const UPDATES_VERSION_PARSE: &str = "updates.version.parse";
    pub const UPDATES_VERSION_COMPARE: &str = "updates.version.compare";
    pub const UPDATES_SCHEDULE_NORMALIZE: &str = "updates.schedule.normalize";
    pub const UPDATES_SCHEDULE_DELAY: &str = "updates.schedule.delay";
    pub const UPDATES_SCHEDULE_HINT: &str = "updates.schedule.hint";
    pub const UPDATES_ATOM_CANDIDATES: &str = "updates.atom.candidates";
    pub const UPDATES_PAGE_INSPECT: &str = "updates.page.inspect";
    pub const UPDATES_ASSETS_SELECT: &str = "updates.assets.select";
    pub const UPDATES_CHECKSUM_PARSE: &str = "updates.checksum.parse";
    pub const UPDATES_PACKAGE_VERIFY: &str = "updates.package.verify";
    pub const UPDATES_CHECK_DECIDE: &str = "updates.check.decide";
    pub const UPDATES_DOWNLOAD_DECIDE: &str = "updates.download.decide";
    pub const UPDATES_INSTALL_DECIDE: &str = "updates.install.decide";
}

pub const ALL_OPERATIONS: &[&str] = &[
    names::AUTOMATION_VALIDATE_ARGUMENTS,
    names::AUTOMATION_PROTOCOL_PREPARE,
    names::AUTOMATION_PROTOCOL_VALIDATE_CALL,
    names::AUTOMATION_PROTOCOL_HOST_ERROR,
    names::AUTOMATION_PROTOCOL_COMPLETE,
    names::AUTOMATION_EXECUTOR_UNKNOWN,
    names::AUTOMATION_EXECUTOR_CAUGHT,
    names::AUTOMATION_GET_INGEST_STATUS_PLAN,
    names::AUTOMATION_GET_INGEST_STATUS_FINISH,
    names::AUTOMATION_CONVERT_FORMAT_PLAN_ARGS,
    names::AUTOMATION_CONVERT_FORMAT_PLAN_RESULT,
    names::AUTOMATION_CONVERT_FORMAT_FINISH,
    names::AUTOMATION_SORT_MEDIA_PLAN,
    names::AUTOMATION_SORT_MEDIA_RECORD,
    names::AUTOMATION_SORT_MEDIA_FINISH,
    names::AUTOMATION_UNDO_SORT_PLAN,
    names::AUTOMATION_UNDO_SORT_UNAVAILABLE,
    names::AUTOMATION_UNDO_SORT_RESULT_PLAN,
    names::AUTOMATION_UNDO_SORT_FINISH,
    names::AUTOMATION_PARSE_MEDIA_PLAN,
    names::AUTOMATION_PARSE_MEDIA_VALIDATE_URL,
    names::AUTOMATION_PARSE_MEDIA_EXCEPTION,
    names::AUTOMATION_PARSE_MEDIA_AFTER_PARSE,
    names::AUTOMATION_PARSE_MEDIA_FINISH,
    names::AUTOMATION_APPLY_WATERMARK_PLAN,
    names::AUTOMATION_APPLY_WATERMARK_PREPARE_EXPORT,
    names::AUTOMATION_APPLY_WATERMARK_FINISH,
    names::AUTOMATION_CREATE_PHOTO_LAYOUT_PLAN,
    names::AUTOMATION_CREATE_PHOTO_LAYOUT_IMPORT_FAILED,
    names::AUTOMATION_CREATE_PHOTO_LAYOUT_OUTPUT_DIR,
    names::AUTOMATION_CREATE_PHOTO_LAYOUT_FINISH,
    names::AUTOMATION_SPLIT_LUT_PLAN,
    names::AUTOMATION_SPLIT_LUT_RESOLVE,
    names::AUTOMATION_SPLIT_LUT_FINISH,
    names::AUTOMATION_CONVERT_TIMELINE_PLAN,
    names::AUTOMATION_CONVERT_TIMELINE_FINISH_LIST,
    names::AUTOMATION_CONVERT_TIMELINE_FINISH_CONVERT,
    names::COMMON_CACHE_READ,
    names::COMMON_CACHE_WRITE,
    names::COMMON_CACHE_CLEAR,
    names::COMMON_TOOL_LOCATE,
    names::COMMON_WAVEFORM_READ,
    names::FORMAT_CATALOG_CLASSIFY,
    names::FORMAT_CATALOG_TARGETS,
    names::FORMAT_CATALOG_DEFAULT,
    names::FORMAT_CATALOG_TRANSCODE,
    names::FORMAT_CATALOG_REMUX,
    names::FORMAT_CATALOG_VIDEOCODEC,
    names::FORMAT_CATALOG_AUDIOCODEC,
    names::FORMAT_CATALOG_DISPLAY,
    names::FORMAT_CATALOG_EXPAND,
    names::FORMAT_PATH_OUTPUTDIR,
    names::FORMAT_PATH_NORMALIZE,
    names::FORMAT_PATH_RESOLVE,
    names::FORMAT_PATH_TEMP,
    names::FORMAT_HISTORY_LOAD,
    names::FORMAT_HISTORY_SAVE,
    names::FORMAT_PROBE,
    names::FORMAT_PROBE_PARSE,
    names::FORMAT_CONVERT,
    names::FORMAT_IMAGES_CONVERT,
    names::WATERMARK_RENDER_BATCH,
    names::LAYOUT_EXPORT_BATCH,
    names::IMAGE_CONVERT_BATCH,
    names::INGEST_TEMPLATE_RESOLVE,
    names::INGEST_SUFFIX_SANITIZE,
    names::INGEST_SUFFIX_RESOLVE,
    names::INGEST_SUFFIX_EXTRACTROOT,
    names::INGEST_SORT_READ,
    names::INGEST_VERIFY_FILE,
    names::INGEST_COPY_FILE,
    names::INGEST_SCAN,
    names::INGEST_LOCATIONS_REFRESH,
    names::INGEST_COPY_PARALLELISM,
    names::INGEST_COPY_PLAN,
    names::INGEST_RETRY_CHECK,
    names::INGEST_RETRY_CORRUPT,
    names::INGEST_MANIFEST_WRITE,
    names::INGEST_MANIFEST_LOAD,
    names::INGEST_SESSION_MARK_UNFINISHED,
    names::INGEST_LOCATIONS_BIND,
    names::INGEST_LOCATIONS_RECOVER,
    names::INGEST_COORDINATOR_AFFECTED,
    names::INGEST_BATCH_PREPARE,
    names::INGEST_BATCH_APPLY,
    names::LUT_PREVIEW_BATCH,
    names::LUT_PREVIEW_SAMPLE,
    names::LUTCUBE_CUBE_LOAD,
    names::LUTCUBE_CUBE_TRYREADGRIDSIZE,
    names::LUTCUBE_CUBE_VALIDDOMAIN,
    names::LUTCUBE_BUILTIN_BUILD,
    names::LUTCUBE_BUILTIN_ENSURE,
    names::LUTCUBE_BUILTIN_MATCH,
    names::LUTCUBE_MAPPER_MAP,
    names::LUTCUBE_MAPPER_NORMALIZEMODE,
    names::LUTCUBE_SIZING_RESOLVE,
    names::LUTCUBE_SIZING_BUILDFILTER,
    names::LUTCUBE_SIZING_BUILDCONTAINFILTER,
    names::LUTCUBE_SIZING_NORMALIZEFPS,
    names::LUTCUBE_DROP_CLASSIFY,
    names::LUTCUBE_DROP_PLAN,
    names::LUTCUBE_DIRCACHE_NORMALIZEROOT,
    names::LUTCUBE_DIRCACHE_TRYSTAT,
    names::LUTCUBE_DIRCACHE_MATCHESFILE,
    names::LUTCUBE_DIRCACHE_LOAD,
    names::LUTCUBE_DIRCACHE_SAVE,
    names::LUTCUBE_DIRCACHE_CLEAR,
    names::LUTCUBE_FRAME_CLAMP,
    names::LUTCUBE_FRAME_DESCRIBE,
    names::LUTCUBE_FRAME_PLAN,
    names::LUTCUBE_FRAME_ARGUMENTS,
    names::LUTCUBE_FRAME_ISVALIDPNG,
    names::LUTCUBE_FRAME_EXTRACT,
    names::LUTCUBE_RESAMPLER_PARSEGRID,
    names::LUTCUBE_RESAMPLER_VALIDATEOPTIONS,
    names::LUTCUBE_RESAMPLER_VALIDATELUT,
    names::LUTCUBE_RESAMPLER_SAMPLENORMALIZED,
    names::LUTCUBE_RESAMPLER_SAMPLE,
    names::LUTCUBE_RESAMPLER_RESAMPLE,
    names::LUTCUBE_RESAMPLER_WRITECUBE,
    names::LUTCUBE_RESAMPLER_VERIFY,
    names::LUTCUBE_SPLIT_VALIDATE,
    names::LUTCUBE_SPLIT_SUGGESTEDFILENAME,
    names::LUTCUBE_SPLIT_QUOTE,
    names::LUTCUBE_SPLIT_TITLE,
    names::LUTCUBE_SPLIT_MODELABEL,
    names::ORIENT_CONTAINER_CAN_PROBE,
    names::ORIENT_CONTAINER_PROBE,
    names::ORIENT_MATRIX_ORTHOGONAL,
    names::ORIENT_ROTATION_PREPARE,
    names::ORIENT_ROTATION_PREPARE_EXACT,
    names::ORIENT_ROTATION_READ,
    names::ORIENT_ROTATION_IDENTITIES,
    names::ORIENT_ROTATION_APPLY,
    names::ORIENT_GPU_POLICY,
    names::ORIENT_HARDWARE_DECODE_SUPPORTED,
    names::ORIENT_POLICY_DECODER_THREADS,
    names::ORIENT_DECIDE_FIRST,
    names::ORIENT_DECIDE_VOTE,
    names::ORIENT_RESULT_UNAVAILABLE,
    names::ORIENT_CACHE_OPEN,
    names::ORIENT_CACHE_LOAD,
    names::ORIENT_CACHE_TRY_GET,
    names::ORIENT_CACHE_PUT,
    names::ORIENT_CACHE_SNAPSHOT,
    names::ORIENT_CACHE_MARK_DIRTY,
    names::ORIENT_CACHE_CLEAR,
    names::ORIENT_CACHE_DESTROY,
    names::ORIENT_CACHE_MODEL_STAMP,
    names::ORIENT_SAFETY_RENAME_IDENTITY,
    names::ORIENT_SAFETY_VALIDATE_INDEPENDENT,
    names::ORIENT_SAFETY_VALIDATE_REMOVAL,
    names::ORIENT_SAFETY_PREPARE_DECISION,
    names::ORIENT_SAFETY_ISOLATED_RESOURCE,
    names::PARSER_MODELS_TARGETSSUMMARY,
    names::PARSER_MODELS_LAYOUT,
    names::PARSER_MODELS_HISTORYDISPLAY,
    names::PARSER_MODELS_MEDIADISPLAY,
    names::PARSER_MODELS_ORDERPATHS,
    names::PARSER_MODELS_AUTHSAVEERROR,
    names::PARSER_MODELS_CREDENTIALSERROR,
    names::PARSER_MODELS_FALLBACKNOTICE,
    names::PARSER_API_ENVELOPE,
    names::PARSER_API_TRANSIENTENVELOPE,
    names::PARSER_API_FORMATERROR,
    names::PARSER_LINKS_EXTRACT,
    names::PARSER_LINKS_ISWEB,
    names::PARSER_SOURCE_NORMALIZE,
    names::PARSER_SOURCE_ISWECHATURL,
    names::PARSER_RESPONSE_PARSE,
    names::PARSER_RESPONSE_FALLBACKMAP,
    names::PARSER_RESPONSE_ISVALIDCOVER,
    names::PARSER_RESPONSE_COLLECTVIDEOURLS,
    names::PARSER_VIDEOJSON_PARSE,
    names::PARSER_THUMB_INSPECT,
    names::PARSER_THUMB_FORMATBYTES,
    names::PARSER_THUMB_PRIMARYCOVER,
    names::PARSER_THUMB_CACHEKEY,
    names::PARSER_CLI_EXTRACTJSON,
    names::PARSER_CLI_FORMATERROR,
    names::PARSER_DOWNLOAD_REFERER,
    names::PARSER_DOWNLOAD_PROXYURI,
    names::PARSER_DOWNLOAD_FINALEXTENSION,
    names::PARSER_DOWNLOAD_SANITIZEFILENAME,
    names::PARSER_DOWNLOAD_SAFEKEY,
    names::PARSER_DOWNLOAD_BASENAME,
    names::PARSER_DOWNLOAD_FORMATERROR,
    names::PARSER_DOWNLOAD_SAFEHOST,
    names::PHOTO_LAYOUT_VALIDATE,
    names::PHOTO_LAYOUT_RESOLVE_GRID,
    names::PHOTO_LAYOUT_COMPUTE,
    names::PHOTO_LAYOUT_CROP,
    names::PHOTO_LAYOUT_SCALE,
    names::PHOTO_LAYOUT_NORMALIZE_ROTATION,
    names::PHOTO_LAYOUT_COPY_FOR_EXPORT,
    names::PHOTO_LAYOUT_GROUPS,
    names::PHOTO_LAYOUT_BOUNDS_OF,
    names::PHOTO_LAYOUT_TOUCHING,
    names::PHOTO_LAYOUT_FIND_SNAP,
    names::PHOTO_LAYOUT_FIND_GROUP_SNAP,
    names::PHOTO_LAYOUT_FIND_INSERTION,
    names::PHOTO_LAYOUT_SETTINGS_MAX_BYTES,
    names::PHOTO_LAYOUT_SETTINGS_NORMALIZE,
    names::PHOTO_LAYOUT_WORKSPACE_IMPORT_SUMMARY,
    names::PHOTO_LAYOUT_WORKSPACE_OUTPUT_DIRECTORY,
    names::PHOTO_LAYOUT_WORKSPACE_PRINT_HINT,
    names::PHOTO_LAYOUT_WORKSPACE_GRID_DIMENSION,
    names::PHOTO_LAYOUT_WORKSPACE_MOVE_INDEX,
    names::PHOTO_LAYOUT_WORKSPACE_IMPORT_PLAN,
    names::PHOTO_LAYOUT_WORKSPACE_CAPTURE_UNDO,
    names::PHOTO_LAYOUT_WORKSPACE_RECORD_UNDO,
    names::PHOTO_LAYOUT_WORKSPACE_APPLY_HISTORY,
    names::PHOTO_LAYOUT_WORKSPACE_PREPARE_EXPORT,
    names::PHOTO_LAYOUT_WATERMARK_NORMALIZE,
    names::PHOTO_LAYOUT_WATERMARK_SOURCES,
    names::PHOTO_LAYOUT_JSON_READ,
    names::PHOTO_LAYOUT_JSON_SAVE,
    names::PHOTO_LAYOUT_STATE_PATHS,
    names::PHOTO_LAYOUT_STATE_LOAD_LAYOUT,
    names::PHOTO_LAYOUT_STATE_LOAD_PHOTOS,
    names::PHOTO_LAYOUT_STATE_LOAD_WATERMARK,
    names::PHOTO_LAYOUT_STATE_LOAD_EXPORT_SETTINGS,
    names::PHOTO_LAYOUT_STATE_SAVE_CANVAS,
    names::PHOTO_LAYOUT_STATE_SAVE_WATERMARK,
    names::PHOTO_LAYOUT_STATE_SAVE_EXPORT_SETTINGS,
    names::PHOTO_LAYOUT_WORKFLOW_BEGIN,
    names::PHOTO_LAYOUT_WORKFLOW_PLAN_PATHS,
    names::PHOTO_LAYOUT_WORKFLOW_PUBLISH,
    names::PHOTO_LAYOUT_WORKFLOW_CLEANUP,
    names::PHOTO_WATERMARK_LAYOUT_CALCULATE,
    names::PHOTO_WATERMARK_LAYOUT_DRAG,
    names::PHOTO_WATERMARK_PLACEMENT_NORMALIZE,
    names::PHOTO_WATERMARK_SLOT_NORMALIZE,
    names::PHOTO_WATERMARK_PRESET_NORMALIZE,
    names::PHOTO_WATERMARK_OPTIONS_NORMALIZE,
    names::PHOTO_WATERMARK_PRESET_VALID_NAME,
    names::PHOTO_WATERMARK_PRESET_FOLDER,
    names::PHOTO_WATERMARK_PRESET_FILE_PATH,
    names::PHOTO_WATERMARK_PRESET_READY,
    names::PHOTO_WATERMARK_PRESET_SELECT_VALIDATE,
    names::PHOTO_WATERMARK_PRESET_SLOT_SELECTED,
    names::PHOTO_WATERMARK_PRESET_CACHE_PLAN,
    names::PHOTO_WATERMARK_PRESET_IMPORT_BEGIN,
    names::PHOTO_WATERMARK_PRESET_IMPORT_COMMIT,
    names::PHOTO_WATERMARK_PRESET_IMPORT_CLEANUP,
    names::PHOTO_WATERMARK_PRESET_REMOVE_CACHE,
    names::PHOTO_WATERMARK_OUTPUT_EXPAND,
    names::PHOTO_WATERMARK_OUTPUT_DESTINATION,
    names::PHOTO_WATERMARK_OUTPUT_PUBLISH,
    names::PHOTO_WATERMARK_OUTPUT_EXPORT_PLAN,
    names::PHOTO_WATERMARK_OUTPUT_APPLY_OUTCOMES,
    names::PHOTO_WATERMARK_OUTPUT_PUBLISH_PLANNED,
    names::PHOTO_WATERMARK_OUTPUT_CLEANUP,
    names::PLAYER_MPV_PROBE,
    names::PLAYER_MPV_OPEN,
    names::PLAYER_MPV_RENDER,
    names::PLAYER_MPV_PAUSE,
    names::PLAYER_MPV_SEEK,
    names::PLAYER_MPV_WAIT,
    names::PLAYER_MPV_PROPERTY,
    names::PLAYER_MPV_POSITION,
    names::PLAYER_VIDEO_PROBE,
    names::PLAYER_VIDEO_OPEN,
    names::PLAYER_VIDEO_NEXT,
    names::PLAYER_VIDEO_AUDIO_CLOCK,
    names::PLAYER_AUDIO_START,
    names::PLAYER_AUDIO_POLL,
    names::PLAYER_AUDIO_STATE,
    names::PLAYER_AUDIO_CANCEL,
    names::PLAYER_CLOSE,
    names::RESOLVE_TIMELINE_PROJECTFPS,
    names::RESOLVE_TIMELINE_ISEMPTYTRACK,
    names::RESOLVE_TIMELINE_PARSE,
    names::RESOLVE_DISCOVERY_SCAN,
    names::RESOLVE_CACHE_NORMALIZEROOT,
    names::RESOLVE_CACHE_NORMALIZEKEY,
    names::RESOLVE_CACHE_TRYSTAT,
    names::RESOLVE_CACHE_MATCHESFILE,
    names::RESOLVE_CACHE_CAPTURESTAMPS,
    names::RESOLVE_CACHE_DIRSUNCHANGED,
    names::RESOLVE_CACHE_BUILDSEGMENTS,
    names::RESOLVE_CACHE_BUILDENTRY,
    names::RESOLVE_CONVERTER_EXPORT,
    names::RESOLVE_PATCHER_PATCH,
    names::RESOLVE_CONVERSION_RUN,
    names::SETTINGS_NORMALIZE,
    names::SETTINGS_STORE_READ,
    names::SETTINGS_STORE_COMMIT,
    names::SETTINGS_MERGE,
    names::SETTINGS_TOOL_RESOLVEMPVPATH,
    names::SETTINGS_TOOL_NORMALIZEMPVPATH,
    names::SETTINGS_TOOL_SAVEMPV,
    names::SETTINGS_ACCENT_TRYNORMALIZE,
    names::SETTINGS_ACCENT_NORMALIZE,
    names::SETTINGS_ACCENT_RGB,
    names::SETTINGS_SHELL_ISAUTOSTART,
    names::SETTINGS_SHELL_STARTHIDDEN,
    names::SETTINGS_SHELL_CLOSETOTRAY,
    names::SETTINGS_FONT_NORMALIZE,
    names::SETTINGS_LEGACY_PLAN,
    names::SETTINGS_LEGACY_IMPORT,
    names::SETTINGS_HOME_CONSOLIDATE,
    names::SETTINGS_BACKUP_EXPORT,
    names::SETTINGS_BACKUP_PREPAREIMPORT,
    names::SETTINGS_BACKUP_APPLYIMPORT,
    names::SETTINGS_BACKUP_RESTORE,
    names::SETTINGS_BACKUP_FINALIZEIMPORT,
    names::SETTINGS_BACKUP_CANROLLBACK,
    names::SETTINGS_BACKUP_ROLLBACK,
    names::SETTINGS_BACKUP_FINDINVALIDPATHS,
    names::SETTINGS_STARTUP_BUILDTASKNAME,
    names::SETTINGS_STARTUP_CREATETASKXML,
    names::SETTINGS_STARTUP_MATCHESTASK,
    names::SETTINGS_STARTUP_ISLEGACYCOMMAND,
    names::SETTINGS_STARTUP_VALIDATELEGACYTASK,
    names::SORTER_ENUMERATE,
    names::SORTER_PROBE_BATCH,
    names::SORTER_DURATION_BATCH,
    names::SORTER_FRAMES_BATCH,
    names::SORTER_ONNX_OPEN,
    names::SORTER_ONNX_BATCH,
    names::SORTER_ONNX_SOFTMAX,
    names::SORTER_ONNX_CLOSE,
    names::SORTPLAN_NAMING_NORMALIZE,
    names::SORTPLAN_CACHE_MATCH,
    names::SORTPLAN_CACHE_VALIDATE,
    names::SORTPLAN_EXTENSION_IS_CATEGORY_FOLDER,
    names::SORTPLAN_EXTENSION_DESCRIBE,
    names::SORTPLAN_EXTENSION_OUTCOME,
    names::SORTPLAN_EXTENSION_PREVIEW,
    names::SORTPLAN_EXTENSION_FINISH,
    names::SORTPLAN_ORIENTATION_GROUP,
    names::SORTPLAN_ORIENTATION_ACCEPTS,
    names::SORTPLAN_ORIENTATION_INHERITED,
    names::SORTPLAN_ORIENTATION_VISUAL,
    names::SORTPLAN_ORIENTATION_CACHE_VALID,
    names::SORTPLAN_ORIENTATION_PLAN,
    names::SORTPLAN_ORIENTATION_COPY_PLAN,
    names::SORTPLAN_ORIENTATION_COPY_RENAMED,
    names::SORTPLAN_ORIENTATION_COPY_COPIED,
    names::SORTPLAN_ORIENTATION_EXISTING,
    names::SORTPLAN_ORIENTATION_ARCHIVE_DECIDE,
    names::SORTPLAN_ORIENTATION_ARCHIVE_RESULT,
    names::SORTPLAN_ORIENTATION_ROTATION_PREPARE,
    names::SORTPLAN_ORIENTATION_ROTATION_FAILED,
    names::SORTPLAN_ORIENTATION_ROTATION_APPLIED,
    names::SORTPLAN_ORIENTATION_VERIFY,
    names::SORTPLAN_ORIENTATION_DELETE_DECIDE,
    names::SORTPLAN_ORIENTATION_DELETE_RESULT,
    names::SORTPLAN_ORIENTATION_COMPLETE,
    names::SORTPLAN_REPORT_EXTENSION,
    names::SORTPLAN_REPORT_ORIENTATION,
    names::SORTSTATE_NAMING_BASE_NAME,
    names::SORTSTATE_NAMING_CATEGORY_FOLDER_NAME,
    names::SORTSTATE_NAMING_CATEGORY_FOLDER_SUFFIX,
    names::SORTSTATE_NAMING_EXTENSION_FOLDER_NAME,
    names::SORTSTATE_NAMING_IS_VIDEO_BUCKET_SUFFIX,
    names::SORTSTATE_NAMING_NORMALIZE_FOLDER_NAME,
    names::SORTSTATE_NAMING_NORMALIZE_ORIENTATION_FOLDER_NAMES,
    names::SORTSTATE_NAMING_COERCE_FOLDER_NAME,
    names::SORTSTATE_NAMING_TRY_NORMALIZE_FOLDER_NAME,
    names::SORTSTATE_PATHS_IS_VALID_OVERRIDE,
    names::SORTSTATE_PATHS_STATE_ROOT,
    names::SORTSTATE_PATHS_NORMALIZE_ROOT,
    names::SORTSTATE_PATHS_ROOT_KEY,
    names::SORTSTATE_PATHS_FOR_ROOT,
    names::SORTSTATE_PATHS_STATE_DIRECTORY,
    names::SORTSTATE_PATHS_REPORT_ROOT,
    names::SORTSTATE_PATHS_REPORT_FOR_DATE,
    names::SORTSTATE_PATHS_REPORT_TODAY,
    names::SORTSTATE_PATHS_REPORT_ENSURE_TODAY,
    names::SORTSTATE_PATHS_REPORT_ENSURE_DIRECTORY,
    names::SORTSTATE_PATHS_REPORT_NEW_PATH,
    names::SORTSTATE_PATHS_REPORT_CHECK,
    names::SORTSTATE_PATHS_ABSOLUTE_PATH,
    names::SORTSTATE_PATHS_SAME_PATH,
    names::SORTSTATE_PATHS_CANONICAL_ROOT,
    names::SORTSTATE_PATHS_CHECK_PATH,
    names::SORTSTATE_PATHS_CHECK_STATE_PATH,
    names::SORTSTATE_PATHS_REQUIRE_ABSENT,
    names::SORTSTATE_PATHS_READ_IDENTITY,
    names::SORTSTATE_PATHS_READ_IDENTITY_OR_ABSENT,
    names::SORTSTATE_PATHS_REQUIRE_IDENTITY,
    names::SORTSTATE_PATHS_REQUIRE_SOURCE_IDENTITY,
    names::SORTSTATE_PATHS_RESOLVE_LOCATION,
    names::SORTSTATE_PATHS_LOCK_TARGET,
    names::SORTSTATE_MIGRATION_TRY_MIGRATE,
    names::SORTSTATE_MANIFEST_CREATE,
    names::SORTSTATE_MANIFEST_ROOT,
    names::SORTSTATE_MANIFEST_HAS_PENDING,
    names::SORTSTATE_MANIFEST_ENSURE_WRITABLE,
    names::SORTSTATE_MANIFEST_CHECK_PATHS,
    names::SORTSTATE_MANIFEST_BEGIN,
    names::SORTSTATE_MANIFEST_BEGIN_ROTATION,
    names::SORTSTATE_MANIFEST_MARK,
    names::SORTSTATE_MANIFEST_COMMIT_REMOVAL_BEGIN,
    names::SORTSTATE_MANIFEST_APPLY,
    names::SORTSTATE_MANIFEST_TRANSFORMED_PREPARE,
    names::SORTSTATE_MANIFEST_TRANSFORMED_COMMIT,
    names::SORTSTATE_MANIFEST_TRANSFORMED_FAIL,
    names::SORTSTATE_MANIFEST_TRANSFORMED_CLEANUP,
    names::SORTSTATE_MANIFEST_RELOAD,
    names::SORTSTATE_MANIFEST_FINISH,
    names::SORTSTATE_MANIFEST_DISPOSE,
    names::SORTSTATE_STORE_LOAD,
    names::SORTSTATE_STORE_SAVE,
    names::SORTSTATE_STORE_RESOLVE_LOCATION,
    names::SORTSTATE_UNDO_CAN,
    names::SORTSTATE_UNDO_BEGIN,
    names::SORTSTATE_UNDO_ADVANCE,
    names::SORTSTATE_UNDO_FAIL,
    names::SORTSTATE_UNDO_FIND_LATEST_MANIFEST,
    names::SORTSTATE_EXTENSION_BEGIN_PREPARE,
    names::SORTSTATE_EXTENSION_SAVE_BUILD,
    names::SORTSTATE_EXTENSION_CAN,
    names::SORTSTATE_EXTENSION_UNDO,
    names::MEDIA_PROBE_BATCH,
    names::MEDIA_KEYFRAME_BATCH,
    names::MEDIA_FRAME_BATCH,
    names::THUMBNAIL_IMAGE_BATCH,
    names::THUMBNAIL_VIDEO_BATCH,
    names::TOOLS_CATALOG_LOAD,
    names::TOOLS_CATALOG_GET,
    names::TOOLS_CACHE_FIND,
    names::TOOLS_LOCATE_LOCAL,
    names::TOOLS_LOCATE_FOLDER,
    names::TOOLS_LOCATE_FIND,
    names::TOOLS_VALIDATE_START,
    names::TOOLS_VALIDATE_FINISH,
    names::TOOLS_INSTALL_BEGIN,
    names::TOOLS_INSTALL_PACKAGE,
    names::TOOLS_INSTALL_COMMIT,
    names::TOOLS_INSTALL_CLEANUP,
    names::TOOLS_INSTALL_RANGE_HEAD,
    names::TOOLS_INSTALL_RANGE_ACCEPT,
    names::TOOLS_VERSION_LATEST,
    names::UPDATES_IO_VERSION_ERROR,
    names::UPDATES_IO_CACHE_CLEANUP_VERSIONS,
    names::UPDATES_IO_CACHE_CLEANUP_RUNS,
    names::UPDATES_IO_CACHE_CLEAN_CHECK,
    names::UPDATES_IO_CACHE_CLEAN_FAILURE,
    names::UPDATES_IO_CACHE_RUN_LAYOUT,
    names::UPDATES_IO_STAGE_DIRECTORY,
    names::UPDATES_IO_STAGE_COUNT,
    names::UPDATES_IO_STAGE_PLAN,
    names::UPDATES_IO_STAGE_VERIFY,
    names::UPDATES_IO_LAUNCH_PLAN,
    names::UPDATES_IO_SERVICE_CHECK_START,
    names::UPDATES_IO_SERVICE_CHECK_FINISH,
    names::UPDATES_IO_SERVICE_CHECK_CANCEL,
    names::UPDATES_IO_SERVICE_MARK_SKIPPED,
    names::UPDATES_IO_SERVICE_DOWNLOAD_START,
    names::UPDATES_IO_SERVICE_DOWNLOAD_PROGRESS,
    names::UPDATES_IO_SERVICE_DOWNLOAD_VERIFYING,
    names::UPDATES_IO_SERVICE_DOWNLOAD_READY,
    names::UPDATES_IO_SERVICE_DOWNLOAD_CANCEL,
    names::UPDATES_IO_SERVICE_ERROR_DESCRIBE,
    names::UPDATES_IO_SOURCE_POLICY,
    names::UPDATES_IO_SOURCE_CANDIDATE_ERROR,
    names::UPDATES_IO_SOURCE_REQUEST_PLAN,
    names::UPDATES_IO_SOURCE_URI_CHECK,
    names::UPDATES_IO_SOURCE_RESPONSE_STATUS,
    names::UPDATES_IO_DOWNLOAD_LIMITS,
    names::UPDATES_IO_DOWNLOAD_RESUME,
    names::UPDATES_IO_DOWNLOAD_TRANSFER,
    names::UPDATES_IO_DOWNLOAD_ANNOUNCED,
    names::UPDATES_IO_DOWNLOAD_COMPLETE,
    names::UPDATES_IO_DOWNLOAD_RETRY,
    names::UPDATES_VERSION_PARSE,
    names::UPDATES_VERSION_COMPARE,
    names::UPDATES_SCHEDULE_NORMALIZE,
    names::UPDATES_SCHEDULE_DELAY,
    names::UPDATES_SCHEDULE_HINT,
    names::UPDATES_ATOM_CANDIDATES,
    names::UPDATES_PAGE_INSPECT,
    names::UPDATES_ASSETS_SELECT,
    names::UPDATES_CHECKSUM_PARSE,
    names::UPDATES_PACKAGE_VERIFY,
    names::UPDATES_CHECK_DECIDE,
    names::UPDATES_DOWNLOAD_DECIDE,
    names::UPDATES_INSTALL_DECIDE,
];
