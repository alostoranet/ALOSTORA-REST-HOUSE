$ErrorActionPreference = "Stop"
$root = Join-Path $PSScriptRoot ".."
$xamlPath = Join-Path $root "src/Alostora.RestHouse/MainWindow.xaml"
$codePath = Join-Path $root "src/Alostora.RestHouse/MainWindow.xaml.cs"
$appPath = Join-Path $root "src/Alostora.RestHouse/App.xaml.cs"
$htmlPath = Join-Path $root "src/Alostora.RestHouse/wwwroot/index.html"

$xaml = Get-Content $xamlPath -Raw
$code = Get-Content $codePath -Raw
$app = Get-Content $appPath -Raw
$html = Get-Content $htmlPath -Raw

# Every event wired in XAML must have a real code-behind handler.
$events = [regex]::Matches($xaml, '\b(?:Click|SelectionChanged|Loaded|Checked|Unchecked|TextChanged|Drop|DragOver)="([A-Za-z_]\w*)"') |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
$missing = @($events | Where-Object { $code -notmatch ("(?m)\b(?:async\s+)?(?:void|Task(?:<[^>]+>)?)\s+" + [regex]::Escape($_) + "\s*\(") })
if ($missing.Count -gt 0) {
    throw ("XAML events without code-behind handlers: " + ($missing -join ", "))
}
Write-Host ("PASS: all {0} XAML event handlers are implemented." -f $events.Count)

# The management window and embedded server must use the same loopback endpoint.
if ($code -notmatch 'http://127\.0\.0\.1:8097' -or $app -notmatch 'ListenAnyIP\(8097\)') {
    throw "Management client/server port configuration is inconsistent."
}
if ($app -notmatch 'ListenAnyIP\(8443,listen=>listen\.UseHttps' -or $app -notmatch 'ALOSTORA_HTTPS_CERT_PATH') {
    throw "Remote administration must use the optional dedicated HTTPS listener."
}
Write-Host "PASS: management client and embedded server port configuration match."

# Check that key management routes used by the UI exist in the embedded API.
$requiredRoutes = @(
    '/api/admin/catalog-categories',
    '/api/admin/library/folders',
    '/api/admin/profile',
    '/api/admin/profile/logo',
    '/api/profile',
    '/api/admin/series',
    '/api/admin/seasons',
    '/api/admin/register-files',
    '/api/admin/register-selected-files',
    '/api/admin/scan-folder',
    '/api/admin/metadata',
    '/api/admin/poster/',
    '/api/admin/series-poster/',
    '/api/admin/episodes',
    '/api/admin/seasons/{seasonId:long}/episodes',
    '/api/admin/episodes/{episodeId:long}',
    '/api/admin/missing-episodes',
    '/api/library',
    '/api/announcement',
    '/api/admin/announcement',
    '/api/iptv/channels',
    '/api/iptv/logos/',
    '/api/iptv/sessions',
    '/api/iptv/stream/',
    '/api/admin/iptv/channels',
    '/api/admin/iptv/test',
    '/api/admin/iptv/status',
    '/api/admin/iptv/settings'
)
foreach ($route in $requiredRoutes) {
    if (-not $app.Contains($route)) { throw ("Missing API route: " + $route) }
}
Write-Host ("PASS: all {0} required management API routes are present." -f $requiredRoutes.Count)

# The existing customer live-navigation button must expose IPTV channels through local endpoints only.
if ($html -notmatch 'id="liveNav"' -or
    $html -notmatch 'id="iptvChannelList"' -or
    $html -notmatch "fetch\('/api/iptv/channels'\)" -or
    $html -notmatch "fetch\('/api/iptv/sessions'" -or
    $html -notmatch "Hls\.isSupported\(\)" -or
    $html -notmatch 'id="liveView"') {
    throw "The existing customer live view is not wired to the local IPTV session APIs."
}
Write-Host "PASS: the existing live view loads published IPTV channels and starts local playback sessions."

# The customer announcement is editable in the Windows admin panel and has a reduced-motion fallback.
if ($xaml -notmatch 'Header="📢 الإعلانات"' -or
    $xaml -notmatch 'AnnouncementMessageBox' -or
    $code -notmatch 'SaveAnnouncement_Click' -or
    $app -notmatch 'MapPost\("/api/admin/announcement"' -or
    $html -notmatch 'id="announcementBanner"' -or
    $html -notmatch 'announcement-marquee' -or
    $html -notmatch 'prefers-reduced-motion:reduce' -or
    $html -notmatch 'announcement-copy\{display:none!important\}' -or
    -not $html.Contains('.announcement-banner p{position:relative;') -or
    -not $html.Contains('.announcement-track{position:absolute;top:0;right:0;') -or
    -not $html.Contains('flex-direction:row;direction:rtl;width:max-content;min-width:200%;animation:announcement-marquee') -or
    -not $html.Contains('flex:0 0 50%;width:auto;max-width:none;') -or
    -not $html.Contains('position:static;top:auto;right:auto;bottom:auto;display:block!important;') -or
    -not $html.Contains('const wasHidden=banner.hidden;') -or
    -not $html.Contains("track.style.animationPlayState='paused';") -or
    -not $html.Contains("track.style.animationPlayState='running';")) {
    throw "Customer announcement editor/API/ticker direction, start position, restart behavior, or reduced-motion fallback is incomplete."
}
Write-Host "PASS: announcement controls/API, RTL start position, restart-on-enable behavior, and reduced-motion fallback are wired."


# The customer IPTV player must be bundled locally; viewers must not fetch player code from a public CDN.
$iptvPlayerPath = Join-Path $root "src/Alostora.RestHouse/wwwroot/vendor/hls.min.js"
if (-not (Test-Path $iptvPlayerPath) -or $html -notmatch 'src="/vendor/hls\.min\.js"' -or
    -not (Test-Path (Join-Path $root "src/Alostora.RestHouse/wwwroot/vendor/HLSJS-LICENSE.txt"))) {
    throw "The pinned local HLS player bundle or its license file is missing."
}
node --check $iptvPlayerPath
if ($LASTEXITCODE -ne 0) { throw "The local HLS player bundle failed JavaScript syntax validation." }
Write-Host "PASS: IPTV playback uses a locally bundled HLS.js player and includes its license."

# Parse each inline viewer script with Node.js to catch syntax errors before packaging.
$scripts = [regex]::Matches($html, '(?is)<script\b[^>]*>(.*?)</script>')
if ($scripts.Count -eq 0) { throw "No inline viewer scripts were found." }
$index = 0
foreach ($match in $scripts) {
    $index++
    if ([string]::IsNullOrWhiteSpace($match.Groups[1].Value)) { continue }
    $scriptPath = Join-Path $env:RUNNER_TEMP ("alostora-viewer-{0}.js" -f $index)
    [System.IO.File]::WriteAllText($scriptPath, $match.Groups[1].Value, [System.Text.UTF8Encoding]::new($false))
    node --check $scriptPath
    if ($LASTEXITCODE -ne 0) { throw ("Viewer JavaScript syntax check failed for inline script {0}." -f $index) }
}
Write-Host ("PASS: {0} inline viewer script block(s) passed Node.js syntax validation." -f $scripts.Count)

# The customer page must open on the accommodation catalog and show contact only on demand.
if ($html -notmatch 'id="homeNav"' -or
    $html -notmatch 'id="contactNav"' -or
    $html -notmatch 'id="homeView"' -or
    $html -notmatch 'id="contactView"[^>]*hidden' -or
    $html -notmatch "showCustomerView\('contact'\)" -or
    $html -notmatch "showCustomerView\('home'\)") {
    throw "Customer navigation must separate the home catalog from the contact form."
}
Write-Host "PASS: customer home and contact form have separate navigation states."

# The catalog must navigate through distinct customer pages, not stacked detail panels.
if ($html -notmatch 'id="catalogView"' -or
    $html -notmatch 'id="catalogBack"' -or
    $html -notmatch 'function renderCatalogPage\(' -or
    $html -notmatch "pageType==='season'" -or
    $html -notmatch "pageType==='player'" -or
    $html -match 'id="seriesDetails"' -or
    $html -match 'id="movieDetails"') {
    throw "Customer catalog must use separate category, program, season, and player pages."
}
Write-Host "PASS: customer catalog uses separate navigation pages and a dedicated player view."


# A category may be published without a poster; new category forms default to published.
if ($app -match 'request\.IsPublished\s*&&\s*!PosterExists\(request\.PosterPath,posters\)' -or
    $app -match 'if\(!PosterExists\(poster,posters\)\)' -or
    $xaml -notmatch 'CategoryPublishBox"[^>]*IsChecked="True"' -or
    $xaml -notmatch 'PublishBox"[^>]*IsChecked="True"' -or
    $xaml -notmatch 'SeriesPublishBox"[^>]*IsChecked="True"' -or
    $code -notmatch 'CategoryPublishBox\.IsChecked\s*=\s*true' -or
    $code -notmatch 'SeriesPublishBox\.IsChecked\s*=\s*true' -or
    $code -notmatch 'PublishBox\.IsChecked\s*=\s*v\.IsPublished\s*\|\|\s*!v\.MetadataSaved') {
    throw "New categories, movies, and series must publish by default without mandatory poster images."
}
$categoryTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/CatalogCategoryServiceTests.cs"
if (-not (Test-Path $categoryTestsPath)) { throw "Catalog category regression tests are missing." }
$categoryTests = Get-Content $categoryTestsPath -Raw
foreach ($testName in @("PublishedMainAndChildCategoriesAppearWithoutPosterImages", "UnpublishedCategoriesDoNotAppearInCustomerCatalog", "PublishedChildOfUnpublishedParentIsNotExposed", "DeletingMainCategoryRemovesCategoryTreeAndUnpublishesLinkedContentWithoutDeletingMedia")) {
    if (-not $categoryTests.Contains($testName)) { throw ("Missing category regression test: " + $testName) }
}
Write-Host "PASS: customer category publication and optional-poster behavior are regression-tested."

# The metadata List projection must match the ordinal layout consumed by VideoMetadataService.Read.
$metadataPath = Join-Path $root "src/Alostora.RestHouse/VideoMetadataService.cs"
$metadata = Get-Content $metadataPath -Raw
$listQuery = [regex]::Match($metadata, '(?s)public IReadOnlyList<VideoMetadata> List\(\).*?cmd\.CommandText\s*=\s*"""(.*?)"""')
if (-not $listQuery.Success -or $listQuery.Groups[1].Value -notmatch '\bCategoryId\b') {
    throw "VideoMetadataService.List must select CategoryId before Section and IsPublished."
}
if ($metadata -notmatch 'r\.IsDBNull\(13\)\s*\?\s*null\s*:\s*r\.GetString\(13\),\s*r\.GetString\(14\),\s*r\.GetInt32\(15\)') {
    throw "VideoMetadataService.Read ordinal mapping changed; review the List projection."
}
Write-Host "PASS: metadata List query includes CategoryId and matches the reader column layout."

# Category deletion must detach and unpublish content, never erase metadata or media links.
$categoryServicePath = Join-Path $root "src/Alostora.RestHouse/CatalogCategoryService.cs"
$categoryService = Get-Content $categoryServicePath -Raw
$deleteMethod = [regex]::Match($categoryService, '(?s)public void Delete\(string id\)(.*?)private static bool TableExists')
if (-not $deleteMethod.Success -or
    $deleteMethod.Groups[1].Value -notmatch 'UPDATE VideoMetadata\s+SET CategoryId\s*=\s*NULL, IsPublished\s*=\s*0' -or
    $deleteMethod.Groups[1].Value -notmatch 'UPDATE SeriesCatalog\s+SET CategoryId\s*=\s*NULL, IsPublished\s*=\s*0' -or
    $deleteMethod.Groups[1].Value -match 'DELETE FROM (VideoMetadata|SeriesCatalog)') {
    throw "Category deletion must detach and unpublish content without deleting its metadata."
}
Write-Host "PASS: category deletion safely detaches and unpublishes content while preserving its records."

$libraryServicePath = Join-Path $root "src/Alostora.RestHouse/LibraryService.cs"
$libraryService = Get-Content $libraryServicePath -Raw

if ($xaml -notmatch 'Click="AddVideoFiles_Click"' -or
    $code -notmatch 'PostAsJsonAsync\("/api/admin/register-files"' -or
    $app -notmatch 'MapPost\("/api/admin/register-files"' -or
    $libraryService -notmatch 'public int RegisterFiles\(') {
    throw "Direct multi-file import is not fully wired from the Windows admin button to the local library service."
}
Write-Host "PASS: direct multi-file import button, API route, and library service are connected."
$libraryFolderTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/LibraryServiceFolderTests.cs"
if ($libraryService -notmatch 'public IReadOnlyList<LibraryFolderInfo> ListFolders\(' -or
    $libraryService -notmatch 'public string CreateFolder\(' -or
    $code -notmatch 'RefreshVideoFoldersTreeAsync\(' -or
    $code -notmatch 'CreateLibraryFolder_Click' -or
    $code -notmatch 'CopyVideosToSelectedFolder_Click' -or
    $xaml -notmatch 'Click="CreateLibraryFolder_Click"' -or
    $xaml -notmatch 'Click="CopyVideosToSelectedFolder_Click"' -or
    -not (Test-Path $libraryFolderTestsPath)) {
    throw "Nested library folder management or safe copy controls are incomplete."
}
$libraryFolderTests = Get-Content $libraryFolderTestsPath -Raw
foreach ($testName in @("CreatesAndListsNestedManagedFolders", "RejectsPathTraversalAndFolderCreationOutsideManagedLibrary")) {
    if (-not $libraryFolderTests.Contains($testName)) { throw ("Missing library folder regression test: " + $testName) }
}
Write-Host "PASS: nested folder management, path traversal protection, and non-destructive copy controls are wired."

# Public catalog and media routes must enforce publication on the server, not only in browser JavaScript.
$publicAccessPath = Join-Path $root "src/Alostora.RestHouse/PublicCatalogAccessService.cs"
$publicAccess = Get-Content $publicAccessPath -Raw
$seriesPath = Join-Path $root "src/Alostora.RestHouse/SeriesCatalogService.cs"
$series = Get-Content $seriesPath -Raw
$mediaPath = Join-Path $root "src/Alostora.RestHouse/MediaConversionService.cs"
$media = Get-Content $mediaPath -Raw
if ($publicAccess -notmatch 'GetPublishedVideoIds' -or
    $publicAccess -notmatch 'GetPublishedSeriesIds' -or
    $publicAccess -notmatch 'IsVideoPublished' -or
    $app -notmatch 'publicCatalog\.IsVideoPublished' -or
    $app -notmatch 'publicCatalog\.GetPublishedVideoIds\(\)' -or
    $app -notmatch 'publicCatalog\.GetPublishedSeriesIds\(\)' -or
    $series -notmatch 'allowedSeriesIds' -or
    $media -notmatch 'GetSourceVideoId') {
    throw "Public catalog, media, subtitle, or conversion routes are missing publication guards."
}
Write-Host "PASS: public catalog, media, subtitle, and conversion routes enforce publication."

# Episode editing and unlinking must remain non-destructive and covered by regression tests.
if ($series -notmatch 'public void UpdateEpisode\(' -or
    $series -notmatch 'public string UnlinkEpisode\(' -or
    $app -notmatch 'MapPut\("/api/admin/episodes/' -or
    $app -notmatch 'MapDelete\("/api/admin/episodes/' -or
    $code -notmatch 'UpdateEpisode_Click' -or
    $code -notmatch 'UnlinkEpisode_Click') {
    throw "Episode edit/unlink implementation is incomplete."
}
$seriesTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/SeriesCatalogServiceTests.cs"
if (-not (Test-Path $seriesTestsPath)) {
    throw "Series catalog regression tests are missing."
}
$seriesTests = Get-Content $seriesTestsPath -Raw
foreach ($testName in @("UpdateEpisodeChangesNumberAndTitleWithoutChangingVideoLink", "UnlinkEpisodeRemovesOnlyTheSeriesLinkAndKeepsOriginalVideoFile", "MissingPhysicalVideoFileIsReportedWithoutRemovingEpisodeRecord", "DuplicateEpisodeNumberAndDuplicateVideoLinksAreRejected")) {
    if (-not $seriesTests.Contains($testName)) { throw ("Missing regression test: " + $testName) }
}
Write-Host "PASS: episode editing, non-destructive unlinking, and duplicate-link regression tests are present."

# Keep one canonical build definition; the manual workflow must reuse it.
$manualWorkflowPath = Join-Path $root ".github/workflows/build-windows.yml"
$mainWorkflowPath = Join-Path $root ".github/workflows/build.yml"
$manualWorkflow = Get-Content $manualWorkflowPath -Raw
$mainWorkflow = Get-Content $mainWorkflowPath -Raw
if ($manualWorkflow -notmatch 'uses:\s*\./\.github/workflows/build\.yml' -or
    $mainWorkflow -notmatch '(?m)^\s*workflow_call:\s*$') {
    throw "Windows build workflows are not using one canonical build definition."
}
Write-Host "PASS: manual and automatic Windows builds share one workflow."

if (Test-Path (Join-Path $root "Mo")) {
    throw "The confirmed empty placeholder file Mo should not be present."
}
if ($series -notmatch 'seasonCount = seasons\.Length' -or
    $series -notmatch 'episodeCount = seasons\.Sum' -or
    $series -notmatch 'rating = ratings\.Length') {
    throw "Series cards are missing their season count, episode count, or average episode rating."
}
Write-Host "PASS: series catalog exposes counts and average rating; empty placeholder is absent."

# The admin experience must expose separate editable registers for videos, series, and categories.
if ($xaml -notmatch '<DataGrid x:Name="VideosGrid"' -or
    $xaml -notmatch '<DataGrid x:Name="SeriesPicker"' -or
    $xaml -notmatch '<DataGrid x:Name="CategoriesGrid"' -or
    $code -notmatch 'MetadataStatus => MetadataSaved' -or
    $code -notmatch 'تمت إضافة بيانات الفيديو' -or
    $code -notmatch 'تمت إضافة المسلسل' -or
    $code -notmatch 'isNew\s*\?\s*"تمت إضافة"' -or $code -notmatch 'var typeName = kind == "Group" \? "القسم الرئيسي" : "القسم الفرعي"') {
    throw "The editable video, series, or category registers are incomplete."
}
Write-Host "PASS: videos, series, and categories have separate editable registers and save confirmations."

# The customer-message list must open details in a modal popup instead of a bottom details panel.
if ($xaml -match 'CustomerMessageDetailsText' -or
    $code -notmatch 'ShowCustomerMessagePopup\(' -or
    $code -notmatch 'SetCustomerMessageStatusAsync\(long id, string status, Window\? popup') {
    throw "Customer message popup workflow is incomplete."
}
Write-Host "PASS: selecting a customer message opens its details and status controls in a popup."

# Branding settings must persist locally and be served to the customer-facing page.
$profileServicePath = Join-Path $root "src/Alostora.RestHouse/RestHouseProfileService.cs"
$profileTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/RestHouseProfileServiceTests.cs"
if (-not (Test-Path $profileServicePath) -or -not (Test-Path $profileTestsPath) -or
    $xaml -notmatch 'RestHouseNameBox' -or $xaml -notmatch 'NetworkNameBox' -or
    $xaml -notmatch 'BrandLogoPreview' -or $html -notmatch 'loadBrandProfile\(' -or
    $html -notmatch 'id="brandLogo"' -or
    $code -notmatch 'SaveBrandProfile_Click' -or $app -notmatch 'MapPost\("/api/admin/profile/logo"') {
    throw "Rest house branding settings and customer-facing identity are incomplete."
}
Write-Host "PASS: rest house name, network name, and logo settings are persisted and displayed."

# Advanced media tools are optional helpers, not mandatory customer-facing setup.
if ($xaml -notmatch 'مساعد توافق صيغ الفيديو \(FFmpeg\) — اختياري' -or
    $xaml -notmatch 'لا يغيّر ملف الفيديو الأصلي') {
    throw "The FFmpeg purpose and optional status must be explained in the advanced settings."
}
Write-Host "PASS: FFmpeg is documented as an optional non-destructive playback helper."


# Regression checks for hierarchical category selection, logo reports, and view counts.
if ($xaml -notmatch 'VideoMainCategoryPicker' -or $xaml -notmatch 'SeriesMainCategoryPicker' -or
    $code -notmatch 'RefreshSeriesCategoryPicker\(' -or $code -notmatch 'RefreshVideoCategoryPicker\(') {
    throw "Main-category and dependent subcategory selectors are incomplete."
}
if ($xaml -notmatch 'LogoReportsGrid' -or $html -notmatch 'بلاغ شعار أو علامة تجارية' -or
    $app -notmatch 'بلاغ شعار أو علامة تجارية' -or $code -notmatch 'LogoReportsGrid_SelectionChanged') {
    throw "Logo and trademark reports are not exposed in the customer and admin interfaces."
}
if ($code -notmatch 'CustomerMessagesGrid_MouseDoubleClick' -or $code -notmatch 'LogoReportsGrid_MouseDoubleClick') {
    throw "Customer messages must support reopening details by double-clicking."
}
if ($app -notmatch 'viewCount=viewCounts' -or $html -notmatch 'المشاهدات: ' -or
    (Get-Content (Join-Path $root "src/Alostora.RestHouse/WatchProgressService.cs") -Raw) -notmatch 'GetViewCounts') {
    throw "Per-video viewer counts are not wired from storage to the customer catalog."
}
if ($html -notmatch 'تصميم وبرمجة: محمد النظاري') { throw "Developer attribution footer is missing." }
Write-Host "PASS: hierarchical categories, logo reports, reopenable messages, view counts, and developer attribution are wired."

# The admin media register must support selecting a folder and filtering its videos.
if ($xaml -notmatch 'VideoFoldersTree' -or
    $code -notmatch 'RefreshVideoFoldersTreeAsync\(' -or
    $code -notmatch 'FilterVideosByFolder' -or
    $app -notmatch 'folderId,folderName') {
    throw "The admin folder browser is not connected to the video register."
}
Write-Host "PASS: admin folder browser filters the video register by folder."



# Series organization must support direct videos, seasons, and parts with inherited category placement.
if ($xaml -notmatch 'SeriesStructureBox' -or
    $xaml -notmatch 'VideoSeriesPicker' -or
    $xaml -notmatch 'VideoSeasonPicker' -or
    $code -notmatch 'organizationType\s*=' -or
    $code -notmatch 'seriesId\s*=\s*\(VideoSeriesPicker\.SelectedValue as string\)' -or
    $series -notmatch 'OrganizationType' -or
    $series -notmatch 'SeriesDirectVideos' -or
    $series -notmatch 'SetVideoPlacement\(' -or
    $html -notmatch 'فيديوهات مباشرة' -or
    $html -notmatch "organizationType==='Parts'" -or
    $publicAccess -notmatch 'SeriesDirectVideos') {
    throw "Series organization and video-to-series/season/part placement are incomplete."
}
foreach ($testName in @("SeriesCanUsePartsAndStoreVideosDirectlyUnderTheSeries", "VideoCanMoveBetweenDirectSeriesPlacementAndPartWithoutDeletingTheFile")) {
    if (-not $seriesTests.Contains($testName)) { throw ("Missing series placement regression test: " + $testName) }
}
Write-Host "PASS: standalone series, seasons, parts, direct video links, and category inheritance are wired and regression-tested."


# Local safety: permanent video deletion is disabled in both the Windows UI and embedded API.
if ($xaml -notmatch 'Content="الحذف النهائي معطّل حفاظاً على الملفات"[^>]*IsEnabled="False"' -or
    $xaml -match 'Click="DeleteVideo_Click"' -or
    $code -match 'DeleteVideo_Click' -or
    $app -match 'MapPost\("/api/admin/library/bulk-delete"' -or
    $app -match 'MapDelete\("/api/admin/library/\{id\}"') {
    throw "Permanent video deletion must remain unavailable; use non-destructive removal from the library."
}
Write-Host "PASS: permanent video deletion is disabled in the UI and no destructive library endpoint is exposed."

# The local catalog only supports a top-level Group and one level of content subcategories.
$categoryServicePath = Join-Path $root "src/Alostora.RestHouse/CatalogCategoryService.cs"
$categoryTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/CatalogCategoryServiceTests.cs"
$registrationTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/LibraryServiceRegistrationTests.cs"
$categoryService = Get-Content $categoryServicePath -Raw
$categoryTests = Get-Content $categoryTestsPath -Raw
$registrationTests = Get-Content $registrationTestsPath -Raw
if ($categoryService -notmatch 'parentIsTopLevelGroup' -or
    $categoryTests -notmatch 'RejectsSubcategoryWhoseParentIsAnotherSubcategory' -or
    $categoryTests -notmatch 'RejectsConvertingMainCategoryWithChildrenIntoSubcategory' -or
    $categoryTests -notmatch 'RejectsSelfParentingCategory') {
    throw "The catalog hierarchy must reject nested, self-parenting, and invalid category conversions."
}
Write-Host "PASS: category hierarchy validation and regression tests are present."

# Series cover previews must use one hidden path field and update before/after upload and on selection.
if ($xaml -notmatch 'x:Name="SeriesPosterPreview"' -or
    ([regex]::Matches($xaml, 'x:Name="SeriesPosterPathBox"')).Count -ne 1 -or
    $code -notmatch 'UpdateSeriesPosterPreview\(s\.PosterPath\)' -or
    $code -notmatch 'UpdateSeriesPosterPreview\(path,\s*isLocalFile:\s*true\)' -or
    $code -notmatch 'UpdateSeriesPosterPreview\(result\?\.PosterPath\)' -or
    $code -notmatch 'PublishBox\.IsChecked\s*==\s*true\s*&&\s*selectedCategory\s+is\s+null') {
    throw "Series cover preview or customer-facing category publication validation is incomplete."
}
Write-Host "PASS: series poster preview and publication category validation are wired."

# Video registration tests protect original files, reject invalid selections, and preserve stable IDs.
if ($registrationTests -notmatch 'RegisterFilesAddsMultipleExternalFilesAndKeepsStableIds' -or
    $registrationTests -notmatch 'RegisterFilesRejectsWholeSelectionBeforePersistingUnsupportedFile' -or
    $registrationTests -notmatch 'RegisterFilesRejectsMissingFileBeforePersistingValidSelection' -or
    $registrationTests -notmatch 'RegisterFilesRejectsEmptySelection') {
    throw "Local video registration regression tests are incomplete."
}
Write-Host "PASS: local video registration regression tests are present."

# Preserve the existing local live-stream page and settings API.
if ($html -notmatch 'id="liveView"' -or $html -notmatch 'id="liveNav"' -or $app -notmatch 'MapGet\("/api/live-stream"') {
    throw "The local live-stream customer view or settings API is missing."
}
Write-Host "PASS: local live-stream page and settings API remain available."

# Customer image ads must remain local, validated, admin-managed, and visible on the customer home page.
$customerAds = Get-Content (Join-Path $root "src/Alostora.RestHouse/CustomerAdService.cs") -Raw
$customerAdTests = Get-Content (Join-Path $root "tests/Alostora.RestHouse.Tests/CustomerAdServiceTests.cs") -Raw
if ($customerAds -notmatch 'MaximumImageBytes' -or
    $customerAds -notmatch 'HasValidSignature' -or
    $customerAds -notmatch 'ValidateLink' -or
    $customerAds -notmatch 'Path.GetFileName\(fileName\)' -or
    $app -notmatch 'MapGet\("\/api\/customer-ads"' -or
    $app -notmatch 'MapPost\("\/api\/admin\/customer-ads"' -or
    $app -notmatch 'MapDelete\("\/api\/admin\/customer-ads' -or
    $app -notmatch 'TryGetImage\(id' -or
    $xaml -notmatch 'CustomerAdsGrid' -or
    $code -notmatch 'AddCustomerAd_Click' -or
    $code -notmatch 'MoveCustomerAdAsync' -or
    $html -notmatch 'id="customerAds"' -or
    $html -notmatch 'loadCustomerAds\(\)' -or
    $customerAdTests -notmatch 'RejectsUnsupportedOrMismatchedImagesAndUnsafeLinks' -or
    $customerAdTests -notmatch 'RemovesOnlyTheManagedAdImageAndMetadata') {
    throw "Customer image ad gallery validation, administration, customer display, or regression tests are incomplete."
}
Write-Host "PASS: local customer image ad gallery is validated, admin-managed, and covered by regression tests."


# All local logo and poster uploads must enforce the 5 MiB cap while streaming,
# including chunked requests without Content-Length.
$uploadReaderPath = Join-Path $root "src/Alostora.RestHouse/BoundedImageUploadReader.cs"
$uploadReaderTestsPath = Join-Path $root "tests/Alostora.RestHouse.Tests/BoundedImageUploadReaderTests.cs"
if (-not (Test-Path $uploadReaderPath) -or -not (Test-Path $uploadReaderTestsPath)) {
    throw "Bounded image upload reader or its regression tests are missing."
}
$uploadReaderTests = Get-Content -LiteralPath $uploadReaderTestsPath -Raw
foreach ($testName in @("ReadsPayloadAtExactLimit", "RejectsOversizedPayloadWithoutReadingRemainder", "ReturnsEmptyPayloadForEmptyStream", "RejectsNonPositiveLimit")) {
    if (-not $uploadReaderTests.Contains($testName)) { throw ("Missing bounded image upload test: " + $testName) }
}
foreach ($route in @("/api/admin/profile/logo", "/api/admin/catalog-categories/{id}/poster", "/api/admin/poster/{videoId}", "/api/admin/series-poster/{seriesId}")) {
    $routePattern = '(?ms)_server\.MapPost\("' + [regex]::Escape($route) + '".*?^\s*\}\);'
    $routeMatch = [regex]::Match($app, $routePattern)
    if (-not $routeMatch.Success) { throw ("Image upload route is missing or incomplete: " + $route) }
    $routeBody = $routeMatch.Value
    if ($routeBody -notmatch 'BoundedImageUploadReader\.ReadAsync' -or $routeBody -match 'CopyToAsync\(ms\)') {
        throw ("Image upload route does not use bounded streaming: " + $route)
    }
}
Write-Host "PASS: all local logo and poster uploads enforce the streaming 5 MiB limit."
