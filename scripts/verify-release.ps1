#Requires -Version 7.0
<#
Run from any directory. Only --check connects to a remote host. It uses read-only doctor, list, read, file and Git requests.
Use -SkipLive for a fully offline pass, -SkipPublish to test an existing build.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [switch]$SkipLive,
    [switch]$SkipPublish,
    [Alias("Host","Target")][string]$HostTarget,
    [string]$HostsFile
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$stage = 'version'
$utf8 = [Text.UTF8Encoding]::new($false)
$images = @('home','sample','staged','preview','find','narrow','compact','markdown','tree','rich','workspace','hosts')

function Assert-Gate([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Read-Report([string]$Name) {
    Get-Content -LiteralPath (Join-Path $outDir $Name) -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Invoke-ClientCheck([string]$Mode, [string]$Name) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in "--$Mode", '--out-dir', $outDir) { $start.ArgumentList.Add($argument) }
    if ($Mode -ceq 'check') {
        if ($HostTarget) {
            $start.ArgumentList.Add('--host')
            $start.ArgumentList.Add($HostTarget)
        }
        if ($HostsFile) { $start.ArgumentList.Add('--hosts-file=' + $HostsFile) }
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        $report = Read-Report $Name
        if ($process.ExitCode -ne 0 -or $report.result -cne 'ok') {
            throw "Client exit $($process.ExitCode), phase $($report.phase)"
        }
    } finally {
        $process.Dispose()
    }
    Assert-Gate ($report.version -ceq $Version) 'Unexpected executable version'
    Assert-Gate ($report.real_window_operations -eq 0 -and $report.rejected_operations -eq 0) 'Window operation guard failed'
    if ($Mode -cne 'check') {
        Assert-Gate ($report.host_no_external_process -eq $true -and $report.ssh_processes -eq 0 -and
            $report.tailscale_calls -eq 0) "External process during $Mode"
    }
    return $report
}

function Get-TrueChecks($Report) {
    foreach ($prop in $Report.PSObject.Properties) {
        if ($prop.Value -is [bool]) {
            Assert-Gate $prop.Value "Failed assertion $($prop.Name)"
            $prop.Name
        }
    }
}

function Test-SelfReport($Report) {
    $old = Get-Content -LiteralPath 'checks/release-1.2.1/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $previous = Get-Content -LiteralPath 'checks/release-1.3.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline = @(Get-TrueChecks $old)
    $retained = @(Get-TrueChecks $previous)
    $passed = @(Get-TrueChecks $Report)
    $required = @(
        'notify_background_on_reply','notify_foreground_silent','notify_disabled_silent',
        'notify_history_replied_no_false_alarm','notify_follow_busy_to_waiting','notify_pref_backward_compat',
        'md_blocks_parsed','code_collapse_default_and_copy','find_expands_collapsed_code','md_zoom_and_prepend_stable',
        'cooldown_zero_auto_refresh_once','cooldown_zero_no_storm','trim_button_only_when_needed','disconnect_diagnostics_safe',
        'notify_follow_assistant_only','notify_follow_busy_to_idle','notify_latest_clears','notify_switch_clears',
        'notify_coalesced','notify_disable_clears','code_fold_boundaries_independent','code_highlight_geometry',
        'md_search_wrap_visible','cooldown_guards','cooldown_disconnect_stops','follow_intervals',
        'follow_append_fast_list','follow_append_deferred_list','ssh_fixed_category','ssh_diagnostic_bounded',
        'diagnostic_recovery','trim_locked','commit_disconnect_pending_safe','reconnect_read_only',
        'stage_disconnect_unknown','stage_unknown_not_retried','layout_staged_controls','layout_trim_controls','layout_recovery_controls',
        'versioned_launch','notify_wrong_attempt_silent','late_receipt_keeps_edited_draft','cancel_disconnect_safe'
    )
    Assert-Gate ($baseline.Count -eq 76 -and $old.result -ceq 'ok') 'Unexpected 1.2.1 baseline'
    Assert-Gate ($retained.Count -eq 119 -and $previous.result -ceq 'ok') 'Unexpected 1.3.0 baseline'
    foreach ($key in $baseline + $required) {
        Assert-Gate ($retained -ccontains $key) "Missing 1.3.0 baseline assertion $key"
    }
    $tree = @(
        'tree_three_levels_and_depth_cap','tree_cycle_and_orphan_safe','tree_subtree_recency_sort_and_archive_bottom',
        'tree_archive_only_branch_default_collapsed','tree_toggle_expand_no_selection_change',
        'tree_collapse_hides_chosen_blocks_writes','tree_filter_keeps_ancestor_context','tree_pin_root_moves_subtree',
        'tree_pin_child_elevates_without_duplicate','tree_group_by_project_keeps_subtrees_intact',
        'tree_hide_archived_toggle_and_recover','tree_prefs_backward_compat_and_privacy','tree_layout_narrow_no_clip',
        'tree_no_duplicate_ids_invariant','tree_deep_chain_and_stable_ties','tree_identity_and_json_stable',
        'tree_home_skips_context','tree_context_revokes_checked_window','tree_nested_pins_stay_together',
        'tree_views_local_only','tree_missing_retains_draft','tree_archive_bridge','tree_recover_scrolls_to_selection'
    )
    $v14 = Get-Content -LiteralPath 'checks/release-1.4.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline14 = @(Get-TrueChecks $v14)
    Assert-Gate ($baseline14.Count -eq 142 -and $v14.result -ceq 'ok' -and $v14.version -ceq '1.4.0') 'Unexpected 1.4.0 baseline'
    foreach ($key in $retained + $tree) {
        Assert-Gate ($baseline14 -ccontains $key) "Missing 1.4.0 baseline assertion $key"
    }
    $rich = @(
        'md_cjk_bold_and_inline_styles','md_headings_h1_to_h6_inline','md_lists_nested_and_tasks',
        'md_table_gfm_and_pipe_escape','md_blockquote_nested_rich','md_link_session_jump_and_reveal',
        'md_link_file_and_web_copy_safe','md_security_html_and_schemes_inert','md_user_bubble_stays_literal',
        'md_copy_full_and_code_exact','md_find_across_rich_table_and_code','md_zoom_and_prepend_rich_anchor',
        'md_parser_dos_bounded','md_narrow_table_and_rich_no_clip','md_fenced_code_extended',
        'md_breaks_escapes_and_rules','md_rich_selection_continuous','md_target_whitelist_and_punctuation',
        'md_find_across_inline_boundaries','md_rich_overlay_pixels','md_rich_wheel_forwarding','md_table_scroll_to_hit',
        'md_link_drag_and_release','md_find_wrapped_rects','md_manual_table_anchor',
        'md_comparisons_preserve_inlines','md_html_literal_boundaries','md_list_indent_steps',
        'md_remote_file_locations','md_remote_file_invalid_locations_inert'
    )
    foreach ($key in $baseline14 + $rich) {
        Assert-Gate ($passed -ccontains $key) "Missing assertion $key"
    }
    $v15 = Get-Content -LiteralPath 'checks/release-1.5.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline15 = @(Get-TrueChecks $v15)
    Assert-Gate ($baseline15.Count -eq 172 -and $v15.result -ceq 'ok' -and $v15.version -ceq '1.5.0') 'Unexpected 1.5.0 baseline'
    foreach ($key in $baseline14 + $rich) {
        Assert-Gate ($baseline15 -ccontains $key) "Missing 1.5.0 baseline assertion $key"
    }
    $workspaceChecks = @(
        'ws_toggle_shortcut_and_prefs_compat','ws_concession_chain_three_viewports','ws_splitter_resize_bounds',
        'ws_file_tree_lazy_load_and_filter','ws_file_preview_markdown_and_code_line','ws_file_preview_image_binary_and_secret_blocked',
        'ws_loopback_server_security_guards','ws_loopback_relative_assets_and_links','ws_webview_scheme_whitelist_and_sandbox',
        'ws_html_preview_and_source_toggle','ws_web_address_bar_history_and_external_guard','ws_chat_link_opens_file_html_and_web',
        'ws_chat_link_copy_fallback_and_shift_copy','ws_git_status_and_diff_viewer','ws_git_diff_blocks_secret_and_truncates',
        'ws_overview_deliverables_extraction','ws_session_switch_cancels_stale_workspace_loads','ws_all_operations_strictly_readonly',
        'ws_existing_send_gate_unimpacted','ws_runtime_fallback_safe','ws_refresh_drops_folder_cache',
        'ws_browser_toolbar_navigation','ws_absolute_path_requires_root_match','ws_fallback_opens_source'
    )
    foreach ($key in $baseline15 + $workspaceChecks) {
        Assert-Gate ($passed -ccontains $key) "Missing assertion $key"
    }
    $v16 = Get-Content -LiteralPath 'checks/release-1.6.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline16 = @(Get-TrueChecks $v16)
    Assert-Gate ($baseline16.Count -eq 196 -and $v16.result -ceq 'ok' -and $v16.version -ceq '1.6.0') 'Unexpected 1.6.0 baseline'
    foreach ($key in $baseline16) {
        Assert-Gate ($passed -ccontains $key) "Missing 1.6.0 assertion $key"
    }
    $v20 = Get-Content -LiteralPath 'checks/release-2.0.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline20 = @(Get-TrueChecks $v20)
    Assert-Gate ($baseline20.Count -eq 277 -and $v20.result -ceq 'ok' -and $v20.version -ceq '2.0.0') 'Unexpected 2.0.0 baseline'
    foreach ($key in $baseline20) {
        Assert-Gate ($passed -ccontains $key) "Missing 2.0.0 assertion $key"
    }
    foreach ($key in 'taildesk_mutex','taildesk_resources','taildesk_dialog_default_host','host_data_default','host_data_override',
        'host_data_invalid_override','host_data_roundtrip','host_data_explicit_file','host_data_reparse_guard') {
        Assert-Gate ($passed -ccontains $key) "Missing 2.0.1 assertion $key"
    }
    $v201 = Get-Content -LiteralPath 'checks/release-2.0.1/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline201 = @(Get-TrueChecks $v201)
    Assert-Gate ($baseline201.Count -eq 286 -and $v201.result -ceq 'ok' -and $v201.version -ceq '2.0.1') 'Unexpected 2.0.1 baseline'
    foreach ($key in $baseline201) {
        Assert-Gate ($passed -ccontains $key) "Missing 2.0.1 assertion $key"
    }
    foreach ($key in 'host_source_quick_menu','host_source_quick_switch','host_source_switch_draft_guard',
        'host_source_auto_lock_preserves_draft','host_source_switch_blocked_during_send',
        'host_source_ephemeral','host_source_noop','host_source_summary_json') {
        Assert-Gate ($passed -ccontains $key) "Missing 2.0.2 assertion $key"
    }
    $v202 = Get-Content -LiteralPath 'checks/release-2.0.2/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline202 = @(Get-TrueChecks $v202)
    Assert-Gate ($baseline202.Count -eq 294 -and $v202.result -ceq 'ok' -and $v202.version -ceq '2.0.2') 'Unexpected 2.0.2 baseline'
    foreach ($key in $baseline202) {
        Assert-Gate ($passed -ccontains $key) "Missing 2.0.2 assertion $key"
    }
    foreach ($key in 'model_heading','model_overview','model_unchecked','model_ready','model_absent_and_overflow',
        'model_cancel','model_occupied','model_error_model_not_found','model_error_model_unverified',
        'model_error_invalid_model','model_error_model_ambiguous','model_error_model_unavailable',
        'model_switch_confirmed','model_external_change_invalidates','model_stale_list','model_dialog',
        'model_narrow','model_source_official','model_source_auto','model_host_reset','model_host_reload',
        'model_unpinned_guidance','model_version_guidance') {
        Assert-Gate ($passed -ccontains $key) "Missing 2.1.0 assertion $key"
    }
    $v210 = Get-Content -LiteralPath 'checks/release-2.1.0/self-test.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $baseline210 = @(Get-TrueChecks $v210)
    Assert-Gate ($baseline210.Count -eq 317 -and $v210.result -ceq 'ok' -and $v210.version -ceq '2.1.0') 'Unexpected 2.1.0 baseline'
    foreach ($key in $baseline210 + @('model_direct_autocheck','model_lockscreen_hint','host_quick_trust_cancel',
        'host_quick_trust_confirm','host_dialog_apply_doctor')) {
        Assert-Gate ($passed -ccontains $key) "Missing 2.1.1 assertion $key"
    }
    $hostChecks = @($passed | Where-Object { $_ -cmatch '^(host|ts)_' })
    foreach ($key in 'host_reject_proxy_option','host_reject_help_option','host_reject_newline','host_reject_invalid_port',
        'host_ssh_end_of_options','host_ssh_security_options','host_profiles_roundtrip','host_ssh_config_literals',
        'ts_peer_filter_and_order','ts_direct_ipv4_dns','ts_derp_relay','ts_malformed_json','ts_missing_executable_state',
        'host_dialog_readonly_doctor','host_dialog_unpinned_distinct_from_mismatch','host_dialog_wrong_host_not_unavailable',
        'host_dialog_layout','host_dialog_narrow_layout','host_unpinned_read_only','host_version_read_only',
        'host_switch_send_blocked','host_switch_pending_blocked','host_switch_lock_screen_blocked',
        'host_switch_active_conflict_blocked','host_historical_conflict_session_only','host_proxy_capability_rotated',
        'host_stale_callbacks_discarded','host_same_session_isolated','host_preferences_scoped','host_first_run_guidance') {
        Assert-Gate ($hostChecks -ccontains $key) "Missing host assertion $key"
    }
    Assert-Gate ($hostChecks.Count -ge 22 -and @($hostChecks -clike 'host_*').Count -gt 0 -and
        @($hostChecks -clike 'ts_*').Count -gt 0 -and $Report.tailscale_calls -eq 0) 'Incomplete offline host coverage'
    Assert-Gate ($passed.Count -ge 218 -and $Report.ws_viewports -eq 3 -and $Report.md_layouts -eq 3 -and
        $null -ne $Report.md_anchor_max_delta_px -and $Report.md_anchor_max_delta_px -ge 0 -and $Report.md_anchor_max_delta_px -lt 3 -and
        $Report.md_adversarial_ms -gt 0 -and $Report.md_adversarial_ms -lt 300) 'Incomplete rich text coverage'
    Assert-Gate ($Report.layouts -eq 3 -and $Report.tree_view_cases -ge 96 -and $Report.mock_commits -eq 1 -and
        $null -ne $Report.anchor_delta_px -and [Math]::Abs($Report.anchor_delta_px) -lt 3) 'Layout, anchor or send guard failed'
    return @{
        total = $passed.Count
        host = $hostChecks.Count
        rich = $rich.Count
        workspace = @($passed | Where-Object { $_ -clike 'ws_*' }).Count
    }
}

function Write-ReleaseHashes {
    # Standard sha256sum format, relative to the repo. The manifest cannot hash itself.
    $files = @(Get-ChildItem -LiteralPath $releaseDir,$outDir -Recurse -File | Where-Object FullName -ne $manifest |
        Sort-Object FullName)
    $lines = foreach ($file in $files) {
        $name = $file.FullName.Substring($root.Length+1).Replace('\','/')
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash
        "$hash  $name"
    }
    [IO.File]::WriteAllLines($manifest, [string[]]$lines, $utf8)
    $saved = [IO.File]::ReadAllLines($manifest)
    Assert-Gate ($saved.Length -eq $files.Count) 'Incomplete hash manifest'
    for ($i=0; $i -lt $saved.Length; $i++) {
        $name = $files[$i].FullName.Substring($root.Length+1).Replace('\','/')
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $files[$i].FullName).Hash
        Assert-Gate ($saved[$i] -ceq "$hash  $name") 'SHA256 readback mismatch'
    }
    return $files.Count
}

function Test-PngFrame([string]$Name) {
    $frame = [Drawing.Bitmap]::new((Join-Path $outDir "$Name.png"))
    try {
        Assert-Gate ($frame.RawFormat.Guid -eq [Drawing.Imaging.ImageFormat]::Png.Guid -and
            $frame.Width -ge 320 -and $frame.Height -ge 240) "Invalid PNG $Name"
        # A blank composited pane may still be inside a valid PNG. Detect contiguous
        # black/transparent interior samples while allowing isolated dark text pixels.
        $previous = [int[]]::new(65)
        for ($y=1; $y -le 48; $y++) {
            $row = [int[]]::new(65)
            for ($x=1; $x -le 64; $x++) {
                $pixel = $frame.GetPixel([int]($x*$frame.Width/65), [int]($y*$frame.Height/49))
                if ($pixel.A -lt 230 -or ($pixel.R -lt 12 -and $pixel.G -lt 12 -and $pixel.B -lt 12)) {
                    $row[$x] = 1 + [Math]::Min($row[$x-1],[Math]::Min($previous[$x],$previous[$x-1]))
                    Assert-Gate ($row[$x] -lt 4) "Black or transparent region in PNG $Name"
                }
            }
            $previous = $row
        }
    } finally {
        $frame.Dispose()
    }
}

if ($HostsFile) { $HostsFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($HostsFile) }
Push-Location -LiteralPath $root
try {
    Write-Host '[1/9] Version'
    $project = [xml](Get-Content -LiteralPath 'client/ClaudeTailDesk.csproj' -Raw -Encoding UTF8)
    Assert-Gate ($Version -cmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -and
        $project.Project.PropertyGroup.Version -ceq $Version) 'Version must match ClaudeTailDesk.csproj'
    Assert-Gate ([version]$Version -gt [version]'2.1.0') 'Historical releases are immutable'
    $webViewPackage = @($project.Project.ItemGroup.PackageReference | Where-Object Include -ceq 'Microsoft.Web.WebView2')
    Assert-Gate ($webViewPackage.Count -eq 1 -and $webViewPackage[0].Version -ceq '1.0.4443.33') 'Unexpected WebView2 package version'
    $outDir = Join-Path $root "checks\release-$Version"
    $releaseDir = Join-Path $root "releases\$Version"
    $exe = Join-Path $releaseDir 'ClaudeTailDesk.exe'
    $manifest = Join-Path $outDir 'release-hashes.txt'
    foreach ($path in 'checks','releases',$outDir,$releaseDir) {
        if (Test-Path -LiteralPath $path) {
            Assert-Gate (!((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Unexpected directory link'
        }
    }
    [void][IO.Directory]::CreateDirectory($outDir)
    # Never accept a stale success, PNG or live report after a failed/skipped stage.
    $outputs = @('button-sim.json','host-guards.json','self-test.json','sample-check.json','client-check.json','gate-summary.json','release-hashes.txt')
    $outputs += $images | ForEach-Object { "$_.png" }
    foreach ($name in $outputs) {
        $path = Join-Path $outDir $name
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }

    $stage = 'python'
    Write-Host '[2/9] Python unittest'
    $suite = python -B -m unittest discover -s tests -v 2>&1
    $exitCode = $LASTEXITCODE
    $suite | ForEach-Object { Write-Host "$_" }
    $testLog = $suite -join [Environment]::NewLine
    Assert-Gate ($exitCode -eq 0 -and $testLog -match '(?m)^Ran (\d+) tests? in ' ) 'Python tests failed or were not discovered'
    $testCount = [int]$Matches[1]
    Assert-Gate ($testCount -ge 81 -and $testLog.TrimEnd().EndsWith('OK')) 'Incomplete or skipped Python tests'
    foreach ($name in 'test_listing_parent_and_spawn_kind','test_listing_ignores_untrusted_or_missing_parent',
        'test_listing_breaks_parent_cycles','test_listing_parent_does_not_leak_metadata_or_affect_guard',
        'test_listing_multilevel_real_shape_ignores_stale_start_chain',
        'test_fs_list_sandbox_and_sorting','test_fs_rejects_traversal_and_symlink_escape','test_fs_blocks_sensitive_files',
        'test_fs_read_text_redacts_and_truncates','test_fs_read_image_and_binary','test_fs_raw_whitelist_and_size_limit',
        'test_git_status_non_repo_and_real_repo','test_git_status_subdirectory_isolation_and_cap',
        'test_git_diff_redacts_and_blocks_secrets','test_workspace_actions_never_affect_delivery_or_guard',
        'test_fs_blocks_hard_link_and_checks_resolved_names','test_text_and_diff_redact_credentials_crossing_byte_limit',
        'test_git_content_filter_commands_are_disabled','test_git_diff_pathspec_is_literal_and_output_bounded',
        'test_git_status_deleted_file_keeps_strict_diff_boundary','test_git_diff_unborn_head_combines_index_and_worktree',
        'test_expected_host_match_and_mismatch','test_session_source_auto_official_and_3p',
        'test_auto_recent_beats_stale_larger_index','test_auto_running_beats_newer_larger',
        'test_auto_prefers_non_archived_when_both_running_or_idle','test_auto_probe_scope_and_empty_source',
        'test_auto_ignores_duplicate_activity_and_invalid_dates','test_list_source_summary',
        'test_running_sources_filters_output_and_handles_failure',
        'test_official_session_without_jsonl_handled_safely','test_doctor_readonly_report_and_redaction',
        'test_workspace_actions_enforce_expected_host','test_invalid_session_source_rejected',
        'test_receipt_paths_are_isolated_by_source','test_session_model_and_effort',
        'test_set_model_authoritative_lookup_and_guards','test_window_script_budget','test_default_desktop_versions',
        'test_config_models_are_whitelisted_and_isolated','test_model_path_escape_and_size',
        'test_model_catalog_rejects_redirected_directory','test_published_catalog_and_fallback',
        'test_observed_models_order_limits_and_format') {
        Assert-Gate ($testLog -cmatch "(?m)^$name\s.*\.\.\. ok\s*$") "Missing Python assertion $name"
    }

    $stage = 'button'
    Write-Host '[3/9] Button and remote host guard simulations'
    & .\tests\button.ps1 -OutDir $outDir | Out-Host
    $buttons = @(Read-Report 'button-sim.json')
    Assert-Gate ($buttons.Count -eq 12 -and ($buttons.case | Sort-Object -Unique).Count -eq 12 -and
        $buttons.case -ccontains 'allowed') 'Missing button scenarios'
    foreach ($row in $buttons) {
        Assert-Gate ($row.simulatedClicks -eq [int]($row.case -ceq 'allowed')) 'Unexpected simulated click'
    }

    & .\tests\host-guards.ps1 -OutDir $outDir | Out-Host
    $hostGuards = @(Read-Report 'host-guards.json')
    Assert-Gate ($hostGuards.Count -ge 20 -and ($hostGuards.case | Sort-Object -Unique).Count -eq $hostGuards.Count) 'Missing host guard scenarios'
    foreach ($code in 'host_unpinned','host','invalid_source','version_unsupported','invalid_versions','window_count','invalid_model') {
        Assert-Gate ($hostGuards.error -ccontains $code) "Missing host guard $code"
    }
    foreach ($case in 'bridge_pipe','bridge_label','bridge_stub','default_versions','session_none','session_unique','session_multiple') {
        Assert-Gate ($hostGuards.case -ccontains $case) "Missing bridge guard $case"
    }
    foreach ($row in $hostGuards) {
        Assert-Gate ($null -ne $row.windowOperations -and $row.windowOperations -eq 0) 'Unexpected remote UI operation'
    }
    $menuOut = & .\tests\model-menu.ps1 2>&1
    $menuCode = $LASTEXITCODE
    $menuOut | ForEach-Object { Write-Host "$_" }
    $menuLog = $menuOut -join [Environment]::NewLine
    Assert-Gate ($menuCode -eq 0 -and $menuLog -match '(?m)^PASS (\d+) synthetic menu cases$') 'Model menu simulation failed'
    $modelMenuCases = [int]$Matches[1]
    Assert-Gate ($modelMenuCases -ge 16) 'Incomplete model menu cases'

    $stage = 'oss'
    Write-Host '[4/9] Open-source requirements, privacy and publish'
    $oss = & .\scripts\export-oss-repo.ps1 -CheckOnly
    Assert-Gate ($oss.result -ceq 'ok' -and $oss.privacy_scan -ceq 'ok' -and $oss.files -ge $oss.required -and $oss.required -ge 20) 'Public source validation failed'
    Write-Host "PASS privacy scan ($($oss.files) public files)"
    $stage = 'publish'
    if (!$SkipPublish) {
        # Restore with a local-only source first. NuGet searches its global packages folder before this source.
        $restored = dotnet restore client\ClaudeTailDesk.csproj --source . --nologo 2>&1
        $restoreCode = $LASTEXITCODE
        $restored | ForEach-Object { Write-Host "$_" }
        if ($restoreCode -ne 0) {
            Assert-Gate (($restored -join [Environment]::NewLine) -match '\bNU110[12]\b') 'Offline restore failed'
            dotnet restore client\ClaudeTailDesk.csproj --nologo
            Assert-Gate ($LASTEXITCODE -eq 0) 'dotnet restore failed'
        }
        dotnet publish client\ClaudeTailDesk.csproj -c Release -o $releaseDir --no-restore --nologo
        Assert-Gate ($LASTEXITCODE -eq 0) 'dotnet publish failed'
    }
    Assert-Gate (Test-Path -LiteralPath $exe -PathType Leaf) 'Missing release executable'
    foreach ($library in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll') {
        Assert-Gate (Test-Path -LiteralPath (Join-Path $releaseDir $library) -PathType Leaf) "Missing $library"
    }
    $loader = @(Get-ChildItem -LiteralPath $releaseDir -Recurse -File -Filter 'WebView2Loader.dll')
    Assert-Gate ($loader.Count -ge 1 -and $loader.Where({$_.Length -le 0}).Count -eq 0) 'Missing native WebView2Loader.dll'
    $assembly = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $releaseDir 'ClaudeTailDesk.dll'))
    Assert-Gate ($assembly.Name -ceq 'ClaudeTailDesk' -and $assembly.Version.ToString(3) -ceq $Version) 'Release assembly identity mismatch'

    $stage = 'self-test'
    Write-Host '[5/9] Offline WPF interactions'
    $self = Invoke-ClientCheck 'self-test' 'self-test.json'
    $assertions = Test-SelfReport $self

    $stage = 'sample'
    Write-Host '[6/9] Synthetic gallery'
    $gallery = Invoke-ClientCheck 'sample' 'sample-check.json'
    Assert-Gate ($gallery.ssh_reads -eq 0 -and $gallery.tailscale_calls -eq 0 -and
        $gallery.hosts_preview -is [bool] -and $gallery.hosts_preview -and $gallery.markdown_preview -eq $true -and
        $gallery.tree_preview -is [bool] -and $gallery.tree_preview -and
        $gallery.rich_preview -is [bool] -and $gallery.rich_preview -and
        $gallery.workspace_content -is [bool] -and $gallery.workspace_content -and
        $gallery.workspace_preview -is [bool] -and $gallery.workspace_preview) 'Sample isolation or layout failed'
    $pngs = @(Get-ChildItem -LiteralPath $outDir -File -Filter '*.png')
    Assert-Gate ($pngs.Count -eq 12) 'Expected exactly 12 sample images'
    Add-Type -AssemblyName System.Drawing
    foreach ($name in $images) {
        Test-PngFrame $name
    }

    $stage = 'check'
    Write-Host '[7/9] Read-only remote host check'
    $live = $null
    if (!$SkipLive) {
        $live = Invoke-ClientCheck 'check' 'client-check.json'
        $livePassed = @(Get-TrueChecks $live)
        foreach ($key in 'connected','default_readonly','hierarchy_detected','online_filter','id_filter','correct_selection','initial_rows',
            'workspace_live_fs','workspace_live_git','doctor_live_ok','doctor_list_consistent') {
            Assert-Gate ($livePassed -ccontains $key) "Missing live assertion $key"
        }
        Assert-Gate ($live.children -ge 1 -and $live.max_depth -ge 1 -and $live.archived -ge 0 -and
            ($live.archived -eq 0 -or $livePassed -ccontains 'archive_read_only') -and
            $live.doctor_calls -eq 1 -and
            $live.list_calls -ge 1 -and $live.read_calls -ge 1 -and $live.workspace_fs_calls -ge 1 -and $live.workspace_git_calls -ge 1 -and
            $live.ssh_reads -eq ($live.list_calls+$live.read_calls+$live.workspace_fs_calls+$live.workspace_git_calls+$live.doctor_calls) -and
            $live.ssh_reads -ge 5 -and $live.real_window_operations -eq 0 -and $live.rejected_operations -eq 0) 'Remote read-only verification failed'
    } else { Write-Host 'SKIP -SkipLive' }

    $stage = 'verify-turn-1230'
    Write-Host '[8/9] Historical 1.1.0 evidence'
    $evidence = python -B checks/verify-turn-1230.py
    Assert-Gate ($LASTEXITCODE -eq 0 -and $evidence -match '^PASS: .*9 counterexamples rejected$') 'Historical evidence verification failed'
    Write-Host $evidence

    $stage = 'hashes'
    Write-Host '[9/9] Summary and SHA256 readback'
    $operations = if ($SkipLive) { $self } else { $live }
    $summary = [ordered]@{
        version=$Version; result='ok'; verifiedAt=[DateTimeOffset]::Now.ToString('o')
        published=!$SkipPublish; python_tests=$testCount; button_cases=$buttons.Count
        host_guard_cases=$hostGuards.Count; model_menu_cases=$modelMenuCases; host_assertions=$assertions.host
        privacy_scan=$oss.privacy_scan; public_files=$oss.files; public_required=$oss.required
        hosts_preview=$gallery.hosts_preview
        doctor_calls=$live.doctor_calls; doctor_live_ok=$live.doctor_live_ok
        self_test_assertions=$assertions.total; layouts=$self.layouts; screenshots=$images.Count
        rich_assertions=$assertions.rich; rich_layouts=$self.md_layouts
        workspace_assertions=$assertions.workspace; workspace_preview=$gallery.workspace_preview
        rich_anchor_max_delta_px=$self.md_anchor_max_delta_px; parser_adversarial_ms=$self.md_adversarial_ms
        live_check=if ($SkipLive) {'skipped'} else {'ok'}
        ssh_reads=$live.ssh_reads; list_calls=$live.list_calls; read_calls=$live.read_calls
        workspace_fs_calls=$live.workspace_fs_calls; workspace_git_calls=$live.workspace_git_calls
        workspace_live_fs=$live.workspace_live_fs; workspace_live_git=$live.workspace_live_git
        tree_view_cases=$self.tree_view_cases; tree_preview=$gallery.tree_preview; rich_preview=$gallery.rich_preview
        hierarchy_detected=$live.hierarchy_detected
        session_source=$live.session_source; model_count=$live.model_count; sources_verified=$live.sources_verified
        host_pin=$live.host_pin; version_policy=$live.version_policy
        real_window_operations=$operations.real_window_operations; rejected_operations=$operations.rejected_operations
        ssh_processes=$operations.ssh_processes; tailscale_calls=$operations.tailscale_calls
        evidence_1_1_0='ok'; historical_counterexamples=9; manifest='release-hashes.txt'
    }
    $summaryPath = Join-Path $outDir 'gate-summary.json'
    [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 5), $utf8)
    $hashCount = Write-ReleaseHashes
    Write-Host "PASS $Version - $testCount tests, $($buttons.Count) button cases, $($hostGuards.Count) host guards, $modelMenuCases menu cases, privacy=$($oss.privacy_scan), $($assertions.total) WPF checks, $($images.Count) PNG, live=$($summary.live_check), $hashCount SHA256"
} catch {
    if ($stage -eq 'hashes' -and $summaryPath -and (Test-Path -LiteralPath $summaryPath -PathType Leaf)) {
        Remove-Item -LiteralPath $summaryPath
    }
    [Console]::Error.WriteLine("FAIL [$stage] " + $_.Exception.Message)
    exit 1
} finally {
    Pop-Location
}
