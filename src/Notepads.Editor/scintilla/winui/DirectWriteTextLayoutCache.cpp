// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include "DirectWriteTextLayoutCache.h"

#include <algorithm>
#include <cmath>
#include <functional>
#include <limits>
#include <utility>

namespace Scintilla::Internal {
using Microsoft::WRL::ComPtr;

ComPtr<IDWriteTypography> CreateTextTypography(IDWriteFactory *factory) noexcept {
	// Preserve the same WinUI typography used by the uncached drawing/measurement
	// path. Do not attach device-dependent effects to a retained layout.
	ComPtr<IDWriteTypography> typography;
	if (SUCCEEDED(factory->CreateTypography(&typography)) &&
		SUCCEEDED(typography->AddFontFeature({DWRITE_FONT_FEATURE_TAG_STANDARD_LIGATURES, 1})) &&
		SUCCEEDED(typography->AddFontFeature({DWRITE_FONT_FEATURE_TAG_CONTEXTUAL_LIGATURES, 1})) &&
		SUCCEEDED(typography->AddFontFeature({DWRITE_FONT_FEATURE_TAG_CONTEXTUAL_ALTERNATES, 1})) &&
		SUCCEEDED(typography->AddFontFeature({DWRITE_FONT_FEATURE_TAG_KERNING, 1})) &&
		SUCCEEDED(typography->AddFontFeature({DWRITE_FONT_FEATURE_TAG_TABULAR_FIGURES, 1})))
		return typography;
	return {};
}

ComPtr<IDWriteTextLayout> CreateDrawingTextLayout(IDWriteFactory *factory, IDWriteTextFormat *format,
	std::wstring_view text, float width, float height, bool *cacheable, IDWriteTypography *sharedTypography) noexcept {
	if (cacheable) *cacheable = false;
	ComPtr<IDWriteTextLayout> layout;
	if (text.size() > std::numeric_limits<UINT32>::max() ||
		FAILED(factory->CreateTextLayout(text.data(), static_cast<UINT32>(text.size()),
			format, width, height, &layout))) return {};
	ComPtr<IDWriteTypography> typography;
	if (!sharedTypography) {
		typography = CreateTextTypography(factory);
		sharedTypography = typography.Get();
	}
	if (sharedTypography) {
		const HRESULT applied = layout->SetTypography(sharedTypography, {0, static_cast<UINT32>(text.size())});
		if (cacheable) *cacheable = SUCCEEDED(applied);
	}
	return layout;
}

// A one-shot worker often measures several segments of the same row.
// Probe one neighbour before discarding a layout needed for that paint.
DirectWritePrefixLayouts::Entry *DirectWritePrefixLayouts::Slot(IDWriteTextFormat *format,
	std::wstring_view text, size_t hash, bool inserting) noexcept {
	const auto first = hash % count;
	auto &primary = entries[first];
	auto &next = entries[first + 1 == count ? 0 : first + 1];
	const auto matches = [&](const Entry &entry) noexcept {
		return entry.layout && entry.format.Get() == format &&
			std::wstring_view(entry.text.data(), entry.length) == text;
	};
	if (matches(primary)) return &primary;
	if (matches(next)) return &next;
	if (!inserting) return nullptr;
	return (primary.layout && !next.layout) ? &next : &primary;
}

void DirectWritePrefixLayouts::Remember(IDWriteTextFormat *format, std::wstring_view text,
	ComPtr<IDWriteTextLayout> &&measured) noexcept {
	if (!entries || !measured || text.empty() || text.size() > MaximumEntryUnits) return;
	auto &entry = *Slot(format, text, std::hash<std::wstring_view>{}(text), true);
	entry.format = format;
	entry.layout = std::move(measured);
	std::copy(text.begin(), text.end(), entry.text.begin());
	entry.length = text.size();
}

void DirectWritePrefixLayouts::TransferTo(DirectWritePrefixLayouts &target) noexcept {
	if (!entries || factory.Get() != target.factory.Get()) return;
	for (size_t i = 0; i < count; ++i) {
		auto &entry = entries[i];
		if (entry.layout)
			target.Remember(entry.format.Get(), {entry.text.data(), entry.length}, std::move(entry.layout));
	}
}

ComPtr<IDWriteTextLayout> DirectWritePrefixLayouts::Take(IDWriteTextFormat *format, std::wstring_view text,
	size_t hash, float width, float height, LayoutUse use) noexcept {
	if (!entries) return {};
	auto *entry = Slot(format, text, hash, false);
	if (!entry) return {};
	auto layout = std::move(entry->layout);
	entry->format.Reset();
	// Even when wrapping is off, changing either bound makes DirectWrite
	// lay out the text again on the next Draw. With a fixed leading origin,
	// no trimming and an external clip the box cannot move or truncate ink.
	if (use == LayoutUse::ExternalClip &&
		layout->GetWordWrapping() == DWRITE_WORD_WRAPPING_NO_WRAP &&
		layout->GetReadingDirection() == DWRITE_READING_DIRECTION_LEFT_TO_RIGHT &&
		layout->GetFlowDirection() == DWRITE_FLOW_DIRECTION_TOP_TO_BOTTOM &&
		layout->GetTextAlignment() == DWRITE_TEXT_ALIGNMENT_LEADING &&
		layout->GetParagraphAlignment() == DWRITE_PARAGRAPH_ALIGNMENT_NEAR) {
		DWRITE_TRIMMING trimming{};
		ComPtr<IDWriteInlineObject> sign;
		if (SUCCEEDED(layout->GetTrimming(&trimming, &sign)) && !sign &&
			trimming.granularity == DWRITE_TRIMMING_GRANULARITY_NONE)
			return layout;
	}
	if (FAILED(layout->SetMaxWidth(width)) || FAILED(layout->SetMaxHeight(height))) return {};
	return layout;
}

DirectWriteTextLayoutCache::DirectWriteTextLayoutCache(IDWriteFactory *factory_, IDWriteTextFormat *format_) noexcept :
	factory(factory_), format(format_) {}

IDWriteTypography *DirectWriteTextLayoutCache::Typography() noexcept {
	if (!typography) typography = CreateTextTypography(factory.Get());
	return typography.Get();
}

void DirectWriteTextLayoutCache::Evict(Entry &entry) noexcept {
	if (!entry.layout) return;
	const auto slot = static_cast<size_t>(&entry - entries.data());
	if (const auto bucket = std::exchange(measuredBucket[slot], uint16_t{})) {
		auto &[recent, older] = measured[bucket - 1];
		if (recent == slot + 1) recent = std::exchange(older, uint16_t{});
		else if (older == slot + 1) older = 0;
	}
	textUnits -= entry.text.size();
	--count;
	entry = {};
}

void DirectWriteTextLayoutCache::RememberMeasured(size_t textHash, const Entry &entry) noexcept {
	const auto bucket = textHash % measured.size();
	auto &[recent, older] = measured[bucket];
	const auto slot = static_cast<size_t>(&entry - entries.data());
	const auto index = static_cast<uint16_t>(slot + 1);
	if (recent != index) {
		measuredBucket[slot] = static_cast<uint16_t>(bucket + 1);
		older = recent;
		recent = index;
	}
}

ComPtr<IDWriteTextLayout> DirectWriteTextLayoutCache::FindMeasured(std::wstring_view text, float width, float height) noexcept {
	const auto textHash = std::hash<std::wstring_view>{}(text);
	for (const auto index : measured[textHash % measured.size()]) {
		if (!index) continue;
		auto &entry = entries[index - 1];
		// Never resize an already published layout.
		if (entry.layout && entry.text == text &&
			entry.layout->GetMaxWidth() == width && entry.layout->GetMaxHeight() == height) {
			// The following draw may hit an exact-size entry in another slot.
			// Refresh both the layout and its two-way lookup hint here.
			RememberMeasured(textHash, entry);
			entry.used = ++clock;
			return entry.layout;
		}
	}
	return {};
}

ComPtr<IDWriteTextLayout> DirectWriteTextLayoutCache::Get(std::wstring_view text, float width, float height,
	bool *fullyConfigured, DirectWritePrefixLayouts *prefixes, LayoutUse use, unsigned *misses) {
	if (fullyConfigured) *fullyConfigured = false;
	// Oversized/invalid inputs neither consume the budget nor evict useful rows.
	if (text.empty() || text.size() > MaximumEntryUnits || !std::isfinite(width) || !std::isfinite(height))
		return CreateDrawingTextLayout(factory.Get(), format.Get(), text, width, height, fullyConfigured);
	const size_t textHash = std::hash<std::wstring_view>{}(text);
	const size_t hash = textHash ^
		(std::hash<float>{}(width) << 1) ^ (std::hash<float>{}(height) << 2);
	const size_t first = (hash % (MaximumEntries / Ways)) * Ways;
	Entry *victim = &entries[first];
	const bool canTake = prefixes && prefixes->factory.Get() == factory.Get() && width >= 0 && height >= 0;
	for (size_t i = first; i < first + Ways; ++i) {
		auto &entry = entries[i];
		if (entry.layout && entry.width == width && entry.height == height && entry.text == text &&
			(use == LayoutUse::ExternalClip || (entry.layout->GetMaxWidth() == width && entry.layout->GetMaxHeight() == height))) {
			// A row painted before the measurement handoff can already have
			// an exact-size draw entry. Publish the fresh measured object
			// for subsequent scrolls without mutating the previous one.
			if (canTake && use == LayoutUse::ExternalClip) {
				if (auto fresh = prefixes->Take(format.Get(), text, textHash, width, height, use)) {
					// LRU replacement can put an exact-size copy before a
					// measured one. Keep both instead of converting the exact
					// copy into a second measurement of the same text.
					// The first matching slot may itself be the measurement.
					for (size_t j = i; j < first + Ways; ++j) {
						auto &other = entries[j];
						if (other.layout && other.width == width && other.height == height && other.text == text &&
							other.layout->GetMaxWidth() == fresh->GetMaxWidth() &&
							other.layout->GetMaxHeight() == fresh->GetMaxHeight()) {
							RememberMeasured(textHash, other);
							other.used = ++clock;
							if (fullyConfigured) *fullyConfigured = true;
							return other.layout;
						}
					}
					entry.layout = std::move(fresh);
					RememberMeasured(textHash, entry);
				}
			}
			if (fullyConfigured) *fullyConfigured = true;
			entry.used = ++clock;
			return entry.layout;
		}
		if (entry.used < victim->used) victim = &entry;
	}
	ComPtr<IDWriteTextLayout> layout;
	if (canTake)
		layout = prefixes->Take(format.Get(), text, textHash, width, height, use);
	const bool fromPrefix = !!layout;
	bool cacheable = fromPrefix;
	if (!layout) {
		if (misses) ++*misses;
		layout = CreateDrawingTextLayout(factory.Get(), format.Get(), text, width, height, &cacheable, Typography());
	}
	// Preserve the legacy draw after a typography failure, but retry next time
	// rather than retaining an incompletely configured layout.
	if (!cacheable) return layout;
	if (fullyConfigured) *fullyConfigured = true;
	std::wstring ownedText(text); // Allocate before changing retention/accounting.
	Evict(*victim);
	while (textUnits + text.size() > MaximumTextUnits) {
		auto oldest = std::min_element(entries.begin(), entries.end(), [](const Entry &a, const Entry &b) {
			if (!a.layout) return false;
			return !b.layout || a.used < b.used;
		});
		Evict(*oldest);
	}
	victim->text = std::move(ownedText);
	victim->layout = layout;
	victim->width = width;
	victim->height = height;
	victim->used = ++clock;
	if (fromPrefix && use == LayoutUse::ExternalClip)
		RememberMeasured(textHash, *victim);
	textUnits += text.size();
	++count;
	return layout;
}

float DirectWriteTextWidthCache::Get(std::wstring_view text, DirectWritePrefixLayouts *paint) {
	Entry *victim = nullptr;
	if (!text.empty() && text.size() <= MaximumEntryUnits) {
		const size_t first = (std::hash<std::wstring_view>{}(text) % (MaximumEntries / Ways)) * Ways;
		victim = &entries[first];
		for (size_t i = first; i < first + Ways; ++i) {
			auto &entry = entries[i];
			if (entry.used && std::wstring_view(entry.text.data(), entry.length) == text) {
				entry.used = ++clock;
				return entry.width;
			}
			if (entry.used < victim->used) victim = &entry;
		}
	}
	bool cacheable = false;
	auto layout = CreateDrawingTextLayout(factory.Get(), format.Get(), text, 10000.0F, 1000.0F, &cacheable);
	DWRITE_TEXT_METRICS metrics{};
	if (!layout || FAILED(layout->GetMetrics(&metrics))) return 1.0F;
	if (victim && cacheable) {
		std::copy(text.begin(), text.end(), victim->text.begin());
		victim->length = text.size();
		victim->width = metrics.widthIncludingTrailingWhitespace;
		victim->used = ++clock;
		// The margin draws a new number immediately after measuring it.
		// Transfer once through the usual bounds checks, never retain the
		// layout in the label width cache.
		if (paint && paint->factory.Get() == factory.Get())
			paint->Remember(format.Get(), text, std::move(layout));
	}
	return metrics.widthIncludingTrailingWhitespace;
}

}
