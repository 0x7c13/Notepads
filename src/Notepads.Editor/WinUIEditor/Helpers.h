// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#pragma once

namespace WinUIEditor
{
	inline bool IsApartmentDisconnected(HRESULT result) noexcept
	{
		return result == RPC_E_DISCONNECTED || result == RO_E_CLOSED || result == CO_E_OBJNOTCONNECTED;
	}

	// Admits work only while the app keeps max(32 MiB, limit / 8) free.
	inline bool HasMemoryHeadroom(uint64_t required)
	{
		constexpr uint64_t MinimumReserve = 32 * 1024 * 1024;
		const auto limit = winrt::Windows::System::MemoryManager::AppMemoryUsageLimit();
		const auto used = winrt::Windows::System::MemoryManager::AppMemoryUsage();
		const auto reserve = std::max(MinimumReserve, limit / 8);
		return used < limit && reserve < limit - used && required <= limit - used - reserve;
	}

	bool TryConvertDipSizeToPixels(winrt::Windows::Foundation::Size size, float dpiScale, int &width, int &height) noexcept;
	int ConvertFromDipToPixelUnit(float val, float dpiAdjustmentRatio, bool rounded = true);
	bool IsClassicWindow();
	unsigned int WheelScrollUnits(bool horizontal);
	winrt::Windows::System::VirtualKeyModifiers GetKeyModifiersForCurrentThread();
}
