// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once
#include <icu.h>
#include <cstdint>
#include <string_view>
#include <utility>
namespace WinUIEditor
{
	struct SplitText
	{
		std::string_view first;
		std::string_view second;
		int64_t Length() const noexcept { return static_cast<int64_t>(first.size() + second.size()); }
		uint8_t At(int64_t index) const noexcept
		{
			return static_cast<uint8_t>(index < static_cast<int64_t>(first.size()) ? first[static_cast<size_t>(index)] : second[static_cast<size_t>(index) - first.size()]);
		}
	};
	struct GraphemeEdges {
		int32_t start = -1;
		int32_t end = -1;
	};
	// Native UTF-8 byte offsets. Request just the left (-1) or right (+1)
	// edge for navigation, or both (0) for a paint break inside a cluster.
	// The optional [first, second) prefix of regional indicators is valid
	// only for the same source bytes. Discard it when text changes.
	GraphemeEdges GraphemeAt(SplitText source, int32_t position, int direction,
		std::pair<int32_t, int32_t> *regionalRun = nullptr) noexcept;
	UText *OpenSplitText(UText *text, SplitText source, UErrorCode *status) noexcept;
}
