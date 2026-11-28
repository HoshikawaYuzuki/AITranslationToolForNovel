<script lang="ts">
  import {
    createComparisonJobs,
    getContextPreview,
    getTranslationComparison,
    type ContextPreviewResponse,
    type TranslationComparisonReport,
    type TranslationJobSummary,
    type TranslationMode
  } from '$lib/api/client';

  interface Props {
    novelId: string;
    novelTitle: string;
    novelSegmentCount: number;
    targetLanguage: string;
    provider: 'gemini' | 'openai' | 'mock';
    model: string;
    apiKeyInput?: string;
    jobs: TranslationJobSummary[];
    activeJobId?: string | null;
    onJobsChanged?: () => Promise<void> | void;
  }

  let {
    novelId,
    novelTitle,
    novelSegmentCount,
    targetLanguage,
    provider,
    model,
    apiKeyInput = '',
    jobs,
    activeJobId = null,
    onJobsChanged
  }: Props = $props();

  // Context Preview state
  let startOrder = $state(0);
  let endOrderInput = $state('');
  let previewMode = $state<TranslationMode>('ContextAware');
  let useActiveJobContext = $state(true);
  let previewLoading = $state(false);
  let previewError = $state<string | null>(null);
  let previewData = $state<ContextPreviewResponse | null>(null);

  // Comparison state
  let directJobsForNovel = $derived(
    jobs.filter((j) => j.novelId === novelId && (j.mode ?? 'ContextAware') === 'Direct')
  );
  let contextJobsForNovel = $derived(
    jobs.filter((j) => j.novelId === novelId && (j.mode ?? 'ContextAware') === 'ContextAware')
  );

  let userSelectedDirectJobId = $state('');
  let userSelectedContextJobId = $state('');
  let selectedDirectJobId = $derived(userSelectedDirectJobId || directJobsForNovel[0]?.id || '');
  let selectedContextJobId = $derived(userSelectedContextJobId || contextJobsForNovel[0]?.id || '');
  let runPairLoading = $state(false);
  let compareLoading = $state(false);
  let compareError = $state<string | null>(null);
  let comparisonReport = $state<TranslationComparisonReport | null>(null);

  async function handleBuildPreview() {
    previewLoading = true;
    previewError = null;
    try {
      const trimmedEnd = endOrderInput.trim();
      const parsedEnd = trimmedEnd ? Number(trimmedEnd) : undefined;
      if (trimmedEnd && (!Number.isInteger(parsedEnd) || (parsedEnd ?? 0) < 0)) {
        previewError = 'End order must be a non-negative integer.';
        previewLoading = false;
        return;
      }

      previewData = await getContextPreview(novelId, {
        targetLanguage,
        startOrder,
        endOrder: parsedEnd,
        mode: previewMode,
        jobId: useActiveJobContext && activeJobId ? activeJobId : undefined
      });
    } catch (e) {
      previewError = e instanceof Error ? e.message : 'Failed to build context preview.';
      previewData = null;
    } finally {
      previewLoading = false;
    }
  }

  async function handleQueuePairedComparison() {
    runPairLoading = true;
    compareError = null;
    try {
      const pair = await createComparisonJobs(
        novelId,
        targetLanguage.trim(),
        provider,
        model.trim() || undefined,
        apiKeyInput.trim() || undefined
      );
      selectedDirectJobId = pair.directJob.id;
      selectedContextJobId = pair.contextAwareJob.id;
      await onJobsChanged?.();
      comparisonReport = await getTranslationComparison(pair.directJob.id, pair.contextAwareJob.id);
    } catch (e) {
      compareError = e instanceof Error ? e.message : 'Failed to queue paired comparison jobs.';
    } finally {
      runPairLoading = false;
    }
  }

  async function handleCompareSelected() {
    if (!selectedDirectJobId || !selectedContextJobId) {
      compareError = 'Select both a Direct job and a Context-Aware job to compare.';
      return;
    }
    compareLoading = true;
    compareError = null;
    try {
      comparisonReport = await getTranslationComparison(selectedDirectJobId, selectedContextJobId);
    } catch (e) {
      compareError = e instanceof Error ? e.message : 'Failed to load job comparison.';
      comparisonReport = null;
    } finally {
      compareLoading = false;
    }
  }

  function formatSigned(val: number | null | undefined, unit = ''): string {
    if (val === null || val === undefined) return 'N/A';
    const sign = val > 0 ? '+' : '';
    return `${sign}${val.toLocaleString()}${unit}`;
  }

  function formatDuration(val: number | null | undefined): string {
    if (val === null || val === undefined) return 'N/A';
    return `${val.toLocaleString()} ms`;
  }
</script>

<section class="rounded-xl border border-gray-200 dark:border-gray-800 bg-white dark:bg-gray-900 p-6 shadow-sm space-y-6">
  <div class="flex flex-wrap items-center justify-between gap-2 border-b border-gray-100 dark:border-gray-800 pb-4">
    <div>
      <h2 class="text-xl font-semibold">Context Builder &amp; Mode Comparison (BASI-005)</h2>
      <p class="text-xs text-gray-500 dark:text-gray-400 mt-0.5">
        Novel: <strong>{novelTitle}</strong> · Target: <code>{targetLanguage}</code> · Inspect assembled prompt context and compare Direct vs Context-Aware outputs.
      </p>
    </div>
  </div>

  <!-- 1. Context Preview Box -->
  <div class="space-y-4 rounded-lg border border-gray-200 dark:border-gray-800 p-4 bg-gray-50/50 dark:bg-gray-950/30">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h3 class="text-base font-semibold">1. Context Window Preview</h3>
      <button
        type="button"
        onclick={handleBuildPreview}
        disabled={previewLoading || novelSegmentCount === 0}
        class="px-3.5 py-1.5 bg-indigo-600 hover:bg-indigo-700 text-white text-xs font-medium rounded-lg shadow-sm transition-colors disabled:opacity-50"
      >
        {previewLoading ? 'Building Preview...' : 'Preview Context & Prompt'}
      </button>
    </div>

    <div class="grid grid-cols-1 sm:grid-cols-4 gap-3">
      <div>
        <label for="ctxStartOrder" class="block text-xs font-medium text-gray-700 dark:text-gray-300 mb-1">
          Start Order (0–{Math.max(0, novelSegmentCount - 1)})
        </label>
        <input
          id="ctxStartOrder"
          type="number"
          min="0"
          max={Math.max(0, novelSegmentCount - 1)}
          bind:value={startOrder}
          class="w-full px-3 py-1.5 border border-gray-300 dark:border-gray-700 rounded-lg bg-white dark:bg-gray-800 text-sm"
        />
      </div>

      <div>
        <label for="ctxEndOrder" class="block text-xs font-medium text-gray-700 dark:text-gray-300 mb-1">
          End Order (Optional, max 5 segs)
        </label>
        <input
          id="ctxEndOrder"
          type="text"
          placeholder="Auto (+5)"
          bind:value={endOrderInput}
          class="w-full px-3 py-1.5 border border-gray-300 dark:border-gray-700 rounded-lg bg-white dark:bg-gray-800 text-sm"
        />
      </div>

      <div>
        <label for="ctxPreviewMode" class="block text-xs font-medium text-gray-700 dark:text-gray-300 mb-1">
          Mode
        </label>
        <select
          id="ctxPreviewMode"
          bind:value={previewMode}
          class="w-full px-3 py-1.5 border border-gray-300 dark:border-gray-700 rounded-lg bg-white dark:bg-gray-800 text-sm"
        >
          <option value="ContextAware">Context-Aware (basi-ctx-v1)</option>
          <option value="Direct">Direct Baseline (direct-v1)</option>
        </select>
      </div>

      <div class="flex items-end pb-1.5">
        <label class="inline-flex items-center gap-2 text-xs text-gray-700 dark:text-gray-300 cursor-pointer">
          <input
            type="checkbox"
            bind:checked={useActiveJobContext}
            disabled={!activeJobId}
            class="rounded border-gray-300 text-indigo-600 focus:ring-indigo-500"
          />
          <span>Use active job translations (same target language)</span>
        </label>
      </div>
    </div>

    {#if previewError}
      <div class="p-2.5 bg-red-50 dark:bg-red-950/30 border border-red-200 dark:border-red-900 rounded-lg text-xs text-red-700 dark:text-red-400">
        {previewError}
      </div>
    {/if}

    {#if previewData}
      <div class="space-y-3 pt-2 border-t border-gray-200 dark:border-gray-800 text-xs">
        <div class="flex flex-wrap gap-3 text-gray-600 dark:text-gray-300">
          <span>Mode: <strong>{previewData.mode}</strong> (<code>{previewData.promptVersion}</code>)</span>
          <span>Target Segments: <strong>{previewData.targetSegments.length}</strong></span>
          <span>Preceding Context: <strong>{previewData.precedingContext.length}</strong></span>
          <span>Following Lookahead: <strong>{previewData.followingContext.length}</strong></span>
          <span>Story Memory Items: <strong>{previewData.glossaryTerms.length + previewData.sceneFacts.length + previewData.speechObservations.length}</strong></span>
          <span>Est. Input Tokens: <strong>~{previewData.estimatedInputTokens.toLocaleString()}</strong></span>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-3 gap-3">
          <div class="rounded border border-gray-200 dark:border-gray-700 bg-white dark:bg-gray-900 p-3 space-y-1.5">
            <div class="font-semibold text-gray-700 dark:text-gray-200">Preceding Context (Read-only)</div>
            {#if previewData.precedingContext.length === 0}
              <p class="text-gray-400 italic">None</p>
            {:else}
              {#each previewData.precedingContext as prev (prev.order)}
                <div class="border-l-2 border-blue-400 pl-2 py-0.5">
                  <div class="font-mono text-[10px] text-gray-500">
                    #{prev.order} · {prev.isTranslated ? '[SEG] Translated' : '[CTX-PREV] Source-only'}
                  </div>
                  <p class="text-gray-700 dark:text-gray-300 line-clamp-2">{prev.isTranslated ? prev.translatedText : prev.sourceText}</p>
                </div>
              {/each}
            {/if}
          </div>

          <div class="rounded border border-gray-200 dark:border-gray-700 bg-white dark:bg-gray-900 p-3 space-y-1.5">
            <div class="font-semibold text-gray-700 dark:text-gray-200">Story Memory Selected</div>
            {#if previewData.glossaryTerms.length === 0 && previewData.sceneFacts.length === 0 && previewData.speechObservations.length === 0}
              <p class="text-gray-400 italic">None</p>
            {:else}
              <div class="space-y-1 max-h-36 overflow-y-auto">
                {#each previewData.glossaryTerms as g (g.sourceTerm)}
                  <div class="text-gray-700 dark:text-gray-300">
                    <span class="px-1 py-0.5 rounded bg-purple-100 text-purple-800 dark:bg-purple-900/50 dark:text-purple-300 text-[10px]">{g.category}</span>
                    {g.sourceTerm} -&gt; <strong>{g.translatedTerm}</strong>
                  </div>
                {/each}
                {#each previewData.sceneFacts as f (f.factKey)}
                  <div class="text-gray-700 dark:text-gray-300">
                    <span class="px-1 py-0.5 rounded bg-emerald-100 text-emerald-800 dark:bg-emerald-900/50 dark:text-emerald-300 text-[10px]">{f.factType}</span>
                    {f.factKey}: {f.summary}
                  </div>
                {/each}
                {#each previewData.speechObservations as s (`${s.speakerName}:${s.addresseeName ?? ''}`)}
                  <div class="text-gray-700 dark:text-gray-300">
                    <span class="px-1 py-0.5 rounded bg-amber-100 text-amber-800 dark:bg-amber-900/50 dark:text-amber-300 text-[10px]">{s.speechRegister}</span>
                    {s.speakerName}{s.addresseeName ? ` -> ${s.addresseeName}` : ''}: {s.observation}
                  </div>
                {/each}
              </div>
            {/if}
          </div>

          <div class="rounded border border-gray-200 dark:border-gray-700 bg-white dark:bg-gray-900 p-3 space-y-1.5">
            <div class="font-semibold text-gray-700 dark:text-gray-200">Following Lookahead (Read-only)</div>
            {#if previewData.followingContext.length === 0}
              <p class="text-gray-400 italic">None</p>
            {:else}
              {#each previewData.followingContext as nextSeg (nextSeg.order)}
                <div class="border-l-2 border-amber-400 pl-2 py-0.5">
                  <div class="font-mono text-[10px] text-gray-500">[CTX-NEXT:{nextSeg.order}]</div>
                  <p class="text-gray-700 dark:text-gray-300 line-clamp-2">{nextSeg.sourceText}</p>
                </div>
              {/each}
            {/if}
          </div>
        </div>

        <details class="rounded border border-gray-200 dark:border-gray-700 bg-white dark:bg-gray-900 p-3">
          <summary class="cursor-pointer font-semibold text-gray-700 dark:text-gray-200">
            Inspect Full Assembled Prompt (System + User Prompt)
          </summary>
          <div class="mt-2 space-y-2">
            <div>
              <div class="font-mono text-[10px] uppercase text-gray-500 mb-1">System Prompt</div>
              <pre class="whitespace-pre-wrap text-[11px] font-mono bg-gray-50 dark:bg-gray-950 p-2.5 rounded border border-gray-200 dark:border-gray-800">{previewData.systemPrompt}</pre>
            </div>
            <div>
              <div class="font-mono text-[10px] uppercase text-gray-500 mb-1">User Prompt</div>
              <pre class="whitespace-pre-wrap text-[11px] font-mono bg-gray-50 dark:bg-gray-950 p-2.5 rounded border border-gray-200 dark:border-gray-800">{previewData.userPrompt}</pre>
            </div>
          </div>
        </details>
      </div>
    {/if}
  </div>

  <!-- 2. Direct vs Context-Aware Side-by-Side Comparison -->
  <div class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div>
        <h3 class="text-base font-semibold">2. Direct vs Context-Aware Side-by-Side Comparison</h3>
        <p class="text-xs text-gray-500 dark:text-gray-400">
          Compare a baseline Direct job against a Context-Aware job on the same novel and target language.
        </p>
      </div>
      <button
        type="button"
        onclick={handleQueuePairedComparison}
        disabled={runPairLoading || novelSegmentCount === 0}
        class="px-3.5 py-1.5 bg-blue-600 hover:bg-blue-700 text-white text-xs font-medium rounded-lg shadow-sm transition-colors disabled:opacity-50"
      >
        {runPairLoading ? 'Queuing Pair...' : 'Run Paired Comparison Now'}
      </button>
    </div>

    <div class="grid grid-cols-1 sm:grid-cols-3 gap-3 items-end">
      <div>
        <label for="compareDirectJob" class="block text-xs font-medium text-gray-700 dark:text-gray-300 mb-1">
          Direct Baseline Job ({directJobsForNovel.length})
        </label>
        <select
          id="compareDirectJob"
          value={selectedDirectJobId}
          onchange={(e) => { userSelectedDirectJobId = e.currentTarget.value; }}
          class="w-full px-3 py-1.5 border border-gray-300 dark:border-gray-700 rounded-lg bg-white dark:bg-gray-800 text-sm"
        >
          <option value="">-- Select Direct Job --</option>
          {#each directJobsForNovel as dj (dj.id)}
            <option value={dj.id}>
              {dj.id.slice(0, 8)}… · {dj.targetLanguage} · {dj.status} ({dj.completedSegments}/{dj.totalSegments})
            </option>
          {/each}
        </select>
      </div>

      <div>
        <label for="compareContextJob" class="block text-xs font-medium text-gray-700 dark:text-gray-300 mb-1">
          Context-Aware Job ({contextJobsForNovel.length})
        </label>
        <select
          id="compareContextJob"
          value={selectedContextJobId}
          onchange={(e) => { userSelectedContextJobId = e.currentTarget.value; }}
          class="w-full px-3 py-1.5 border border-gray-300 dark:border-gray-700 rounded-lg bg-white dark:bg-gray-800 text-sm"
        >
          <option value="">-- Select Context-Aware Job --</option>
          {#each contextJobsForNovel as cj (cj.id)}
            <option value={cj.id}>
              {cj.id.slice(0, 8)}… · {cj.targetLanguage} · {cj.status} ({cj.completedSegments}/{cj.totalSegments})
            </option>
          {/each}
        </select>
      </div>

      <div>
        <button
          type="button"
          onclick={handleCompareSelected}
          disabled={compareLoading || !selectedDirectJobId || !selectedContextJobId}
          class="w-full px-4 py-1.5 border border-gray-300 dark:border-gray-700 hover:bg-gray-50 dark:hover:bg-gray-800 text-xs font-semibold rounded-lg transition-colors disabled:opacity-50"
        >
          {compareLoading ? 'Loading Comparison...' : 'Compare Selected Jobs'}
        </button>
      </div>
    </div>

    {#if compareError}
      <div class="p-2.5 bg-red-50 dark:bg-red-950/30 border border-red-200 dark:border-red-900 rounded-lg text-xs text-red-700 dark:text-red-400">
        {compareError}
      </div>
    {/if}

    {#if comparisonReport}
      <div class="space-y-4">
        <!-- Objective Metric Comparison -->
        <div class="overflow-x-auto rounded-lg border border-gray-200 dark:border-gray-700">
          <table class="w-full text-left text-xs">
            <thead class="bg-gray-50 dark:bg-gray-800 text-gray-500 uppercase">
              <tr>
                <th class="px-3 py-2">Metric</th>
                <th class="px-3 py-2">Direct ({comparisonReport.directJob.promptVersion})</th>
                <th class="px-3 py-2">Context-Aware ({comparisonReport.contextAwareJob.promptVersion})</th>
                <th class="px-3 py-2">Delta (Context - Direct)</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-gray-100 dark:divide-gray-800">
              <tr>
                <td class="px-3 py-2 font-medium">Status / Progress</td>
                <td class="px-3 py-2">{comparisonReport.directJob.status} ({comparisonReport.directJob.completedSegments}/{comparisonReport.directJob.totalSegments})</td>
                <td class="px-3 py-2">{comparisonReport.contextAwareJob.status} ({comparisonReport.contextAwareJob.completedSegments}/{comparisonReport.contextAwareJob.totalSegments})</td>
                <td class="px-3 py-2 font-mono">{comparisonReport.deltas.differingSegmentCount}/{comparisonReport.deltas.comparableCompletedSegmentCount} segments differ</td>
              </tr>
              <tr>
                <td class="px-3 py-2 font-medium">Total Tokens</td>
                <td class="px-3 py-2 font-mono">{(comparisonReport.directJob.totalTokens ?? 0).toLocaleString()} (P: {(comparisonReport.directJob.promptTokens ?? 0).toLocaleString()}, C: {(comparisonReport.directJob.completionTokens ?? 0).toLocaleString()})</td>
                <td class="px-3 py-2 font-mono">{(comparisonReport.contextAwareJob.totalTokens ?? 0).toLocaleString()} (P: {(comparisonReport.contextAwareJob.promptTokens ?? 0).toLocaleString()}, C: {(comparisonReport.contextAwareJob.completionTokens ?? 0).toLocaleString()})</td>
                <td class="px-3 py-2 font-mono">{formatSigned(comparisonReport.deltas.totalTokensDelta)} tokens</td>
              </tr>
              <tr>
                <td class="px-3 py-2 font-medium">Requests / Duration</td>
                <td class="px-3 py-2 font-mono">{comparisonReport.directJob.requestCount ?? 0} req · {formatDuration(comparisonReport.directJob.processingDurationMs)}</td>
                <td class="px-3 py-2 font-mono">{comparisonReport.contextAwareJob.requestCount ?? 0} req · {formatDuration(comparisonReport.contextAwareJob.processingDurationMs)}</td>
                <td class="px-3 py-2 font-mono">{formatSigned(comparisonReport.deltas.requestCountDelta)} req · {formatSigned(comparisonReport.deltas.processingDurationMsDelta, ' ms')}</td>
              </tr>
              <tr>
                <td class="px-3 py-2 font-medium">Story Memory Consistency Issues</td>
                <td class="px-3 py-2 font-mono">{comparisonReport.directJob.consistencyIssueCount}</td>
                <td class="px-3 py-2 font-mono">{comparisonReport.contextAwareJob.consistencyIssueCount}</td>
                <td class="px-3 py-2 font-mono">{formatSigned(comparisonReport.deltas.consistencyIssueDelta)}</td>
              </tr>
            </tbody>
          </table>
        </div>

        <!-- Side-by-Side Segment Diffs -->
        <div class="divide-y divide-gray-100 dark:divide-gray-800 max-h-[420px] overflow-y-auto rounded-lg border border-gray-200 dark:border-gray-700">
          {#each comparisonReport.segments as row (row.order)}
            <div class="p-3 grid grid-cols-1 lg:grid-cols-3 gap-3 text-xs">
              <div class="space-y-1">
                <div class="flex items-center gap-2">
                  <span class="font-mono text-gray-500">#{row.order}</span>
                  {#if row.isDifferent}
                    <span class="px-1.5 py-0.5 rounded bg-indigo-100 text-indigo-800 dark:bg-indigo-900/50 dark:text-indigo-300 text-[10px] font-medium">
                      Different
                    </span>
                  {/if}
                </div>
                <p class="text-gray-700 dark:text-gray-300 whitespace-pre-wrap">{row.sourceText}</p>
              </div>

              <div class="space-y-1 lg:border-l lg:border-gray-100 dark:lg:border-gray-800 lg:pl-3">
                <div class="flex items-center justify-between">
                  <span class="font-semibold text-gray-600 dark:text-gray-300">Direct ({row.directStatus})</span>
                  {#if row.directIssueCount > 0}
                    <span class="px-1.5 py-0.5 rounded bg-amber-100 text-amber-800 dark:bg-amber-900/40 dark:text-amber-300 text-[10px]">
                      {row.directIssueCount} issue(s)
                    </span>
                  {/if}
                </div>
                <p class="text-gray-900 dark:text-gray-100 whitespace-pre-wrap">{row.directText || '—'}</p>
              </div>

              <div class="space-y-1 lg:border-l lg:border-gray-100 dark:lg:border-gray-800 lg:pl-3">
                <div class="flex items-center justify-between">
                  <span class="font-semibold text-blue-600 dark:text-blue-400">Context-Aware ({row.contextAwareStatus})</span>
                  {#if row.contextAwareIssueCount > 0}
                    <span class="px-1.5 py-0.5 rounded bg-amber-100 text-amber-800 dark:bg-amber-900/40 dark:text-amber-300 text-[10px]">
                      {row.contextAwareIssueCount} issue(s)
                    </span>
                  {/if}
                </div>
                <p class="text-gray-900 dark:text-gray-100 whitespace-pre-wrap">{row.contextAwareText || '—'}</p>
              </div>
            </div>
          {/each}
        </div>
      </div>
    {/if}
  </div>
</section>
