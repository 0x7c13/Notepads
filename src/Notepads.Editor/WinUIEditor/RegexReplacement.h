// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once
#include <string>
#include <string_view>

namespace WinUIEditor
{
	// A literal token owns its CRLF folding. Substitution boundaries, even
	// empty captures, must never join two independent logical line breaks.
	inline std::wstring CanonicalReplacementLiteral(std::wstring_view input)
	{
		std::wstring canonical;
		canonical.reserve(input.size());
		bool previousCr = false;
		for (size_t i = 0; i < input.size(); ++i)
		{
			auto unit = input[i];
			if (unit == L'\\' && i + 1 < input.size())
			{
				const auto escaped = input[i + 1];
				if (escaped == L'r' || escaped == L'n' || escaped == L't')
				{
					unit = escaped == L't' ? L'\t' : escaped == L'r' ? L'\r' : L'\n';
					++i;
				}
			}
			if (unit == L'\n' && previousCr) { previousCr = false; continue; }
			previousCr = unit == L'\r';
			canonical.push_back(unit == L'\n' ? L'\r' : unit);
		}
		return canonical;
	}
	inline void CanonicalReplacementSource(std::string_view bytes, std::string &buffer)
	{
		buffer.assign(bytes);
		for (char &byte : buffer) if (byte == '\n') byte = '\r';
	}
}
