// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "EditorBaseControl.h"
#include "AutocompletionControl.h"
#include "AutocompletionWrapper.h"
#include <utility>

namespace WinUIEditor
{
	AutocompletionWrapper::AutocompletionWrapper(winrt::DUXC::Control const &control) : Wrapper(control)
	{
	}

	void AutocompletionWrapper::Show(bool visible) noexcept
	{
		if (_retired) return;
		const auto generation = ++_showGeneration;
		const auto apply = [weak = weak_from_this(), generation, visible]() noexcept {
			if (const auto self = weak.lock(); self && !self->_retired && generation == self->_showGeneration)
			{
				try { if (const auto popup = self->_popup.get()) popup.IsOpen(visible); }
				catch (...) { /* A queued visual update may outlive its XAML apartment. */ }
			}
		};
		try
		{
			if (const auto popup = _popup.get())
			{
				popup.Tag(winrt::box_value(visible));
				if (_hasFcu)
				{
					if (const auto queue = winrt::DUD::DispatcherQueue::GetForCurrentThread()) queue.TryEnqueue(apply);
				}
				else popup.Dispatcher().TryRunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, apply);
			}
		}
		catch (...) { /* Showing a suggestion popup is best-effort during teardown. */ }
	}

	void AutocompletionWrapper::Destroy() noexcept
	{
		Retire(false);
	}

	void AutocompletionWrapper::Retire(bool apartmentClosed) noexcept
	{
		_delegate = nullptr;
		if (std::exchange(_retired, true)) return;
		++_showGeneration;
		const auto popupReference = std::exchange(_popup, nullptr);
		if (apartmentClosed) return;
		try
		{
			if (const auto popup = popupReference.get())
			{
				try { popup.Tag(winrt::box_value(false)); } catch (...) {}
				try { popup.IsOpen(false); } catch (...) {}
			}
		}
		catch (...) {}
		Clear();
		try { SelectedIndex(-1); } catch (...) {}
	}

	void AutocompletionWrapper::SetPositionRelative(Scintilla::Internal::PRectangle rc, Wrapper const &wrapper)
	{
		if (_retired) return;
		// Todo: Make sure to position such that the tooltip does not hang off the monitor
		// Transform to root rather than other window because that is how XAML Popup offset will be set
		const auto dpiScale{ LogicalDpi() / 96.f };
		if (!std::isfinite(dpiScale) || dpiScale <= 0) return;
		float x = static_cast<float>(rc.left / dpiScale);
		float y = static_cast<float>(rc.top / dpiScale);
		const auto width = rc.Width() / dpiScale;
		const auto height = rc.Height() / dpiScale;
		if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(width) || !std::isfinite(height) || width < 0 || height < 0 ||
			!wrapper.TransformToRoot(x, y) || !std::isfinite(x) || !std::isfinite(y))
		{
			return;
		}

		if (const auto control{ _control.get().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() })
		{
			control->Width(width);
			control->Height(height);
		}
		if (const auto popup{ _popup.get() })
		{
			popup.HorizontalOffset(x);
			popup.VerticalOffset(y);
		}
	}

	std::shared_ptr<Wrapper> AutocompletionWrapper::Create(winrt::DUXC::Primitives::Popup const &popup, float logicalDpi)
	{
		auto autocompletion{ popup.Child().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() };
		if (!autocompletion)
		{
			autocompletion = winrt::make_self<winrt::WinUIEditor::implementation::AutocompletionControl>();
			autocompletion->MaxWidth(std::numeric_limits<double>::infinity());
			autocompletion->Padding(winrt::DUX::Thickness{ 0, 0, 0, 0 });
			autocompletion->IsTabStop(false);
			autocompletion->HorizontalAlignment(winrt::DUX::HorizontalAlignment::Center);
			autocompletion->VerticalAlignment(winrt::DUX::VerticalAlignment::Center);
			autocompletion->Wrapper()->_popup = popup;
			popup.Child(*autocompletion);
		}
		const auto wrapper = autocompletion->Wrapper();
		wrapper->LogicalDpi(logicalDpi);
		wrapper->_popup = popup;
		wrapper->_retired = false;
		++wrapper->_showGeneration;
		return wrapper;
	}

	void AutocompletionWrapper::Append(winrt::hstring const &text)
	{
		if (const auto control{ _control.get().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() })
		{
			const auto list{ control->ItemsSource().as<winrt::Windows::Foundation::Collections::IObservableVector<winrt::hstring>>() };
			list.Append(text);
		}
	}

	void AutocompletionWrapper::Clear() noexcept
	{
		try
		{
			if (const auto control{ _control.get().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() })
			{
				const auto list{ control->ItemsSource().as<winrt::Windows::Foundation::Collections::IObservableVector<winrt::hstring>>() };
				list.Clear();
			}
		}
		catch (...) { /* ListBox::Clear is noexcept, including during cancellation. */ }
	}

	int AutocompletionWrapper::SelectedIndex()
	{
		const auto control{ _control.get().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() };
		return control ? control->SelectedIndex() : -1;
	}

	void AutocompletionWrapper::SelectedIndex(int value)
	{
		if (const auto control{ _control.get().try_as<winrt::WinUIEditor::implementation::AutocompletionControl>() })
		{
			control->SelectedIndex(value);
		}
	}

	void AutocompletionWrapper::SetListBoxDelegate(Scintilla::Internal::IListBoxDelegate *delegate)
	{
		if (_retired && delegate) return;
		_delegate = delegate;
	}

	void AutocompletionWrapper::NotifyDoubleClick()
	{
		if (_delegate)
		{
			Scintilla::Internal::ListBoxEvent event{ Scintilla::Internal::ListBoxEvent::EventType::doubleClick };
			_delegate->ListNotify(&event);
		}
	}
	void AutocompletionWrapper::NotifySelectionChange()
	{
		if (_delegate)
		{
			Scintilla::Internal::ListBoxEvent event{ Scintilla::Internal::ListBoxEvent::EventType::selectionChange };
			_delegate->ListNotify(&event);
		}
	}
}
