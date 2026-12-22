// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include <cmath>
#include "EditorBaseControl.h"
#if __has_include("EditorBaseControl.g.cpp")
#include "EditorBaseControl.g.cpp"
#endif
#include "EditorWrapper.h"
#include "NativeJournal.h"
#include "Helpers.h"
#include "EditorBaseControlAutomationPeer.h"
#include "AutocompletionWrapper.h"
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include "CallTipControl.h"
#include "AutocompletionControl.h"
#endif
#include "MuiResourceLoader.h"
#include "XamlStringIds.h"
#include <exception>

using namespace ::WinUIEditor;
using namespace winrt;
using namespace DUX;
using namespace DUX::Automation::Peers;
using namespace DUX::Controls;
using namespace DUX::Controls::Primitives;
using namespace DUX::Input;
using namespace DUX::Media;
using namespace DUX::Media::Imaging;
using namespace Windows::Foundation;
using namespace Windows::Foundation::Collections;
using namespace Windows::System;
using namespace Windows::Graphics::Display;
using namespace Windows::ApplicationModel;
using namespace Windows::ApplicationModel::DataTransfer;

namespace winrt::WinUIEditor::implementation
{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	namespace
	{
		struct SurfaceRegistrationProbe : winrt::implements<SurfaceRegistrationProbe,
			::IVirtualSurfaceImageSourceNative, ::ISurfaceImageSourceNativeWithD2D>
		{
			winrt::com_ptr<::IVirtualSurfaceUpdatesCallbackNative> callback;
			HRESULT detachResult{S_OK};
			unsigned int detachCalls{};
			HRESULT STDMETHODCALLTYPE RegisterForUpdatesNeeded(::IVirtualSurfaceUpdatesCallbackNative *value) override {
				if (!value) { ++detachCalls; if (FAILED(detachResult)) return detachResult; }
				callback.copy_from(value); return S_OK;
			}
			HRESULT STDMETHODCALLTYPE SetDevice(::IDXGIDevice *) override { return S_OK; }
			HRESULT STDMETHODCALLTYPE SetDevice(::IUnknown *) override { return S_OK; }
			HRESULT STDMETHODCALLTYPE BeginDraw(RECT, ::IDXGISurface **, POINT *) override { return E_NOTIMPL; }
			HRESULT STDMETHODCALLTYPE BeginDraw(REFRECT, REFIID, void **, POINT *) override { return E_NOTIMPL; }
			HRESULT STDMETHODCALLTYPE EndDraw() override { return S_OK; }
			HRESULT STDMETHODCALLTYPE SuspendDraw() override { return S_OK; }
			HRESULT STDMETHODCALLTYPE ResumeDraw() override { return S_OK; }
			unsigned int invalidations{};
			unsigned int failThrough{};
			HRESULT STDMETHODCALLTYPE Invalidate(RECT) override { return ++invalidations <= failThrough ? E_FAIL : S_OK; }
			HRESULT STDMETHODCALLTYPE GetUpdateRectCount(DWORD *value) override { *value = 0; return S_OK; }
			HRESULT STDMETHODCALLTYPE GetUpdateRects(RECT *, DWORD) override { return S_OK; }
			HRESULT STDMETHODCALLTYPE GetVisibleBounds(RECT *value) override { *value = {}; return S_OK; }
			HRESULT STDMETHODCALLTYPE Resize(INT, INT) override { return S_OK; }
		};
		using DiagnosticSignal = std::shared_ptr<winrt::handle>;
		DiagnosticSignal CreateDiagnosticSignal()
		{
			winrt::handle signal{::CreateEventExW(nullptr, nullptr, 0, EVENT_MODIFY_STATE | SYNCHRONIZE)};
			if (!signal) winrt::throw_last_error();
			return std::make_shared<winrt::handle>(std::move(signal));
		}
		Windows::Foundation::IAsyncAction WaitForDiagnosticSignalAsync(DiagnosticSignal signal, uint64_t deadline)
		{
			const auto owner = winrt::apartment_context{};
			const auto now = ::GetTickCount64();
			if (now >= deadline) co_return;
			co_await winrt::resume_on_signal(signal->get(), Windows::Foundation::TimeSpan{static_cast<int64_t>((deadline - now) * 10000)});
			co_await owner; // Every XAML predicate/call remains on its owning UI thread.
		}
		Windows::Foundation::IAsyncAction WaitForDiagnosticIdleAsync(Windows::UI::Core::CoreDispatcher dispatcher, uint64_t deadline)
		{
			const auto signal = CreateDiagnosticSignal();
			const auto idle = dispatcher.RunIdleAsync([signal](auto const &) { ::SetEvent(signal->get()); });
			co_await WaitForDiagnosticSignalAsync(signal, deadline);
			idle.Cancel(); // A missing idle turn must not extend the original absolute timeout.
		}
	}
#endif
    uint32_t EditorBaseControl::VerticalWheelScrollLines()
    {
        return ::WinUIEditor::WheelScrollUnits(false);
    }

	// Todo: Something about this control is keeping the WinUI 3 versions from closing.
	// Note that making this into a blank control fixes the issue, so it is definitely something here.
	EditorBaseControl::EditorBaseControl()
	{
		DefaultStyleKey(winrt::box_value(L"WinUIEditor.EditorBaseControl"));

		_wrapper = std::make_shared<MainWrapper>(*this);

		_loadedRevoker = Loaded(auto_revoke, { this, &EditorBaseControl::OnLoaded });
		_unloadedRevoker = Unloaded(auto_revoke, { this, &EditorBaseControl::OnUnloaded });
		_layoutUpdatedRevoker = LayoutUpdated(auto_revoke, [weak = get_weak()](IInspectable const &, IInspectable const &) {
			auto self = weak.get();
			if (!self || self->IsFinalized()) return;
			if (std::exchange(self->_drawingVisibilityDirty, false))
				self->UpdateDrawingVisibility();
			if (!self->_viewportGeometryDirty || self->IsFinalized()) return;
			self->_viewportGeometryDirty = false;
			self->_viewportGeometryChanged(*self, nullptr);
		});
		_losingFocusRevoker = LosingFocus(auto_revoke, { this, &EditorBaseControl::OnLosingFocus });

		if (!_hasXamlRoot)
		{
			_displayInformation = DisplayInformation::GetForCurrentView();
		}

		_scintilla = make_self<Scintilla::Internal::ScintillaWinUI>(_wrapper);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		_call = std::make_shared<Scintilla::ScintillaCall>();
		_call->SetFnPtr(reinterpret_cast<SciFnDirectStatus>(_scintilla->WndProc(Scintilla::Message::GetDirectStatusFunction, 0, 0)), _scintilla->WndProc(Scintilla::Message::GetDirectPointer, 0, 0));
#endif

		_editorWrapper = make<implementation::Editor>(get_strong());

		_scintilla->SetWndProcTag(*this);
		_scintilla->SetWndProc(&EditorBaseControl::WndProc);

		auto queue{ _hasFcu ? Windows::System::DispatcherQueue::GetForCurrentThread() : nullptr };
		if (const auto window{ Windows::UI::Core::CoreWindow::GetForCurrentThread() })
		{
			_coreWindowClosedRevoker = window.Closed(auto_revoke,
				[weak = get_weak()](auto const &, auto const &) { if (auto self = weak.get()) self->FinalizeUIResources(); });
		}
		if (queue)
		{
			// Resolve the owner at invocation, including an event snapshot taken
			// before another subscriber releases its last strong reference.
			_shutdownStartingRevoker = queue.ShutdownStarting(auto_revoke,
				[weak = get_weak()](auto const &, auto const &) { if (auto self = weak.get()) self->FinalizeUIResources(); });
		}

		if (_hasFcu)
		{
			// Registering the CharacterReceived event causes undesirable behavior with TSF in CoreWindow (normal UWP)
			// but is required to get text in classic windows (XAML Islands)
			// Todo: Find more ideal way to do this
			// Tried using _tfThreadManager->GetActiveFlags but TF_TMF_IMMERSIVEMODE flag was not accurate
			if (IsClassicWindow())
			{
				_characterReceivedRevoker = CharacterReceived(auto_revoke, { this, &EditorBaseControl::EditorBaseControl_CharacterReceived });
			}
		}
	}

	EditorBaseControl::~EditorBaseControl()
	{
		FinalizeUIResources();
	}

	void EditorBaseControl::FinalizeUIResources() noexcept
	{
		if (!_uiResourcesFinalized.exchange(true))
		{
			// Retire event admission before native layout and text services. An
			// already executing callback also checks IsFinalized at its entry.
			_loadedRevoker.revoke();
			_unloadedRevoker.revoke();
			_losingFocusRevoker.revoke();
			_characterReceivedRevoker.revoke();
			_imageTargetSizeChangedRevoker.revoke();
			_imageTargetPointerMovedRevoker.revoke();
			_imageTargetPointerCaptureLostRevoker.revoke();
			_imageTargetPointerEnteredRevoker.revoke();
			_imageTargetPointerExitedRevoker.revoke();
			_imageTargetPointerWheelChangedRevoker.revoke();
			_imageTargetDragEnterRevoker.revoke();
			_imageTargetDragOverRevoker.revoke();
			_imageTargetDragLeaveRevoker.revoke();
			_imageTargetDropRevoker.revoke();
			_imageTargetDragStartingRevoker.revoke();
			_imageTargetContextRequestedRevoker.revoke();
			_horizontalScrollBarScrollRevoker.revoke();
			_verticalScrollBarScrollRevoker.revoke();
			_xamlRootChangedRevoker.revoke();
			_dpiChangedRevoker.revoke();
			_suspendingRevoker.revoke();
			_layoutUpdatedRevoker.revoke();
			StopObservingDrawingVisibility();
			_drawingVisible = false;
			_isFocused = false;
			try { _scintilla->Finalize(); }
			catch (...)
			{
				// This entry still owns a live UI apartment: attempt visual cleanup
				// before the native-only fallback discards its popup references.
				_wrapper->ReleaseAutocompletePopup();
				_wrapper->ReleaseMouseCaptureElement();
				_scintilla->FinalizeAfterApartmentClosed();
			}
			_wrapper->ReleaseAutocompletePopup();
			_wrapper->ReleaseMouseCaptureElement();
			_wrapper->RetireSurface();
			_vsisNative = nullptr;
		}
	}

	void EditorBaseControl::FinalizeAfterApartmentClosed() noexcept
	{
		if (!_uiResourcesFinalized.exchange(true))
		{
			// Every worker returning to the same closed apartment shares this
			// winner, including popup/capture fields as well as native state.
			_wrapper->ReleaseAutocompletePopup(true);
			_wrapper->ReleaseMouseCaptureElement(true);
			// An apartment-disconnection error proves that owning-thread
			// callbacks can no longer run. Retire their native references even
			// if the host did not deliver its normal shutdown notification.
			_scintilla->FinalizeAfterApartmentClosed();
		}
	}

	winrt::fire_and_forget EditorBaseControl::final_release(std::unique_ptr<EditorBaseControl> self) noexcept
	{
		if (::GetCurrentThreadId() == self->_owningThreadId) co_return;
		try
		{
			// Release must never block a managed finalizer waiting for the UI.
			co_await winrt::resume_background();
			co_await self->_owningApartment;
		}
		catch (winrt::hresult_error const &error)
		{
			if (!::WinUIEditor::IsApartmentDisconnected(error.code())) std::terminate();
			self->FinalizeAfterApartmentClosed();
		}
	}

	WinUIEditor::Editor EditorBaseControl::Editor()
	{
		return _editorWrapper;
	}

	WinUIEditor::EditorUtf8Reader EditorBaseControl::AcquireSaveReader()
	{
		return get_self<implementation::Editor>(Editor())->AcquireUtf8Reader(true);
	}

	void EditorBaseControl::SetBackgroundColor(Windows::UI::Color const &color)
	{
		RequireLiveControl();
		const Scintilla::Internal::ColourRGBA background{ color.R, color.G, color.B, color.A };
		_scintilla->StyleSetBackTransparent(Scintilla::Internal::StyleDefault, background);
		_scintilla->StyleSetBackTransparent(Scintilla::Internal::StyleLineNumber, background);
		_scintilla->SetFoldMarginColorTransparent(true, background);
		_scintilla->SetFoldMarginHiColorTransparent(true, background);
		_scintilla->PublicInvalidateStyleRedraw();
	}

	void EditorBaseControl::PasteText(hstring const &text)
	{
		RequireLiveControl();
		_scintilla->PasteText(std::wstring_view(text));
	}

	void EditorBaseControl::AcquireReadLease() { _scintilla->AcquireReadLease(); }

	void EditorBaseControl::ReleaseReadLease() noexcept { _scintilla->ReleaseReadLease(); }
	void EditorBaseControl::ReplaceDocumentWithUndo(Scintilla::Internal::Document &replacement, int32_t undoToken)
	{
		RequireLiveControl();
		_scintilla->ReplaceDocumentWithUndo(replacement, undoToken);
	}
	void EditorBaseControl::SetLoadedDocument(Scintilla::Internal::Document &replacement)
	{
		RequireLiveControl();
		// Loading replaces content, while the editor's indentation preferences
		// remain in effect. Scintilla stores these options on each document.
		const auto tabWidth = static_cast<int>(PublicWndProc(Scintilla::Message::GetTabWidth, 0, 0));
		const auto indent = static_cast<int>(PublicWndProc(Scintilla::Message::GetIndent, 0, 0));
		const auto useTabs = (PublicWndProc(Scintilla::Message::GetUseTabs, 0, 0) != 0);
		const auto tabIndents = (PublicWndProc(Scintilla::Message::GetTabIndents, 0, 0) != 0);
		const auto backspaceUnindents = (PublicWndProc(Scintilla::Message::GetBackSpaceUnIndents, 0, 0) != 0);
		PublicWndProc(Scintilla::Message::SetDocPointer, 0, reinterpret_cast<Scintilla::sptr_t>(replacement.AsDocumentEditable()));
		// Use Scintilla's setters to update derived indentation and layout state.
		PublicWndProc(Scintilla::Message::SetTabWidth, static_cast<Scintilla::uptr_t>(tabWidth), 0);
		PublicWndProc(Scintilla::Message::SetIndent, static_cast<Scintilla::uptr_t>(indent), 0);
		PublicWndProc(Scintilla::Message::SetUseTabs, static_cast<Scintilla::uptr_t>(useTabs), 0);
		PublicWndProc(Scintilla::Message::SetTabIndents, static_cast<Scintilla::uptr_t>(tabIndents), 0);
		PublicWndProc(Scintilla::Message::SetBackSpaceUnIndents, static_cast<Scintilla::uptr_t>(backspaceUnindents), 0);
	}
	void EditorBaseControl::PublishPreparedReplacement(Scintilla::Internal::Document &replacement, const char *previousText,
		std::unique_ptr<Scintilla::Internal::IContractionState> contraction, bool leased,
		Scintilla::Internal::Selection *mappedSelection, Scintilla::Internal::ReplacementBounds const &bounds)
	{
		RequireLiveControl();
		_scintilla->PublishPreparedReplacement(replacement, previousText, std::move(contraction), leased, mappedSelection, bounds);
	}
	const Scintilla::Internal::Document &EditorBaseControl::LeasedDocument() const { return _scintilla->LeasedDocument(); }
	void EditorBaseControl::SetDisplayLineMap(std::vector<Scintilla::Internal::DisplayGap> gaps, std::vector<Scintilla::Internal::TintedLineRange> tints)
	{
		RequireLiveControl();
		_scintilla->SetDisplayLineMap(std::move(gaps), std::move(tints));
	}
	void EditorBaseControl::SetDisplayColours(unsigned int line, unsigned int gap, unsigned int hatch) { _scintilla->SetDisplayColours(line, gap, hatch); }
	void EditorBaseControl::SetDisplayHighlight(int64_t row, int64_t count, unsigned int colour) { _scintilla->SetDisplayHighlight(row, count, colour); }
	std::shared_ptr<::WinUIEditor::NativeDocumentJournal> EditorBaseControl::PrepareJournalReplacement() { return _scintilla->PrepareJournalReplacement(); }
	uint64_t EditorBaseControl::DocumentSequence() const noexcept { return _scintilla->DocumentSequence(); }
	uint64_t EditorBaseControl::DocumentRevision() const noexcept { return _scintilla->DocumentRevision(); }
	uint64_t EditorBaseControl::SelectionRevision() const noexcept { return _scintilla->SelectionRevision(); }
    bool EditorBaseControl::IsSelectionFromScroll() const noexcept { return _scintilla->IsSelectionFromScroll(); }
    uint64_t EditorBaseControl::DocumentAttachmentGeneration() const noexcept { return _scintilla->DocumentAttachmentGeneration(); }
	bool EditorBaseControl::HasJournal() const noexcept { return _scintilla->HasJournal(); }
	Windows::Foundation::IAsyncAction EditorBaseControl::WaitForTextStoreUnlockAsync()
	{
		auto lifetime = get_strong();
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (std::exchange(_diagnosticFinalizeDuringUnlock, false))
		{
			co_await _scintilla->ProbeRetireWaitingForUnlock(
				[this] { return WaitForTextStoreUnlockAsync(); }, [this] {
					const auto cancellation = std::exchange(_diagnosticUnlockCancellation, nullptr);
					_diagnosticCancelDuringUnlock = false;
					if (cancellation) cancellation.Cancel();
					FinalizeUIResources();
				});
			co_return;
		}
#endif
		while (_scintilla->HasTextStoreLock())
		{
			if (IsFinalized()) winrt::throw_hresult(RO_E_CLOSED);
			co_await resume_foreground(Dispatcher());
		}
		if (IsFinalized()) winrt::throw_hresult(RO_E_CLOSED);
	}
	void EditorBaseControl::StartJournal(std::shared_ptr<::WinUIEditor::NativeJournalFile> file, uint64_t sequence, bool rotate) { _scintilla->StartJournal(std::move(file), sequence, rotate); }
	::WinUIEditor::JournalPrefix EditorBaseControl::AcquireJournalPrefix() { return _scintilla->AcquireJournalPrefix(); }
	std::shared_ptr<::WinUIEditor::NativeJournalFile> EditorBaseControl::ActiveJournalFile() const noexcept { return _scintilla->ActiveJournalFile(); }
	std::vector<std::shared_ptr<::WinUIEditor::NativeJournalFile>> EditorBaseControl::StopJournal() { return _scintilla->StopJournal(); }

	void EditorBaseControl::OnLoaded(IInspectable const &/*sender*/, DUX::RoutedEventArgs const &/*args*/)
	{
		// Following pattern from https://github.com/microsoft/microsoft-ui-xaml/blob/a7183df20367bc0e2b8c825430597a5c1e6871b6/dev/WebView2/WebView2.cpp#L1556

		_isLoaded = true;

		if (IsFinalized() || !IsLoadedCompat())
		{
			return;
		}
		_wrapper->SetScrollStarted([weak = get_weak()] {
			if (auto self = weak.get()) self->_scrollStarted(*self, nullptr);
		});

		// API availability does not imply this element has a live root.
		_xamlRootChangedRevoker.revoke();
		_dpiChangedRevoker.revoke();
		if (const auto root = _hasXamlRoot ? XamlRoot() : nullptr)
		{
			UpdateDpi(static_cast<float>(root.RasterizationScale()));
			_xamlRootChangedRevoker = root.Changed(auto_revoke,
				[weak = get_weak()](auto const &sender, auto const &args) {
					if (auto self = weak.get(); self && !self->IsFinalized())
						self->XamlRoot_Changed(sender, args);
				});
		}
		else
		{
			UpdateDpi(static_cast<float>(_displayInformation ? _displayInformation.RawPixelsPerViewPixel() : 1.0));
			if (_displayInformation)
				_dpiChangedRevoker = _displayInformation.DpiChanged(auto_revoke,
				[weak = get_weak()](auto const &sender, auto const &args) {
					if (auto self = weak.get(); self && !self->IsFinalized())
						self->DisplayInformation_DpiChanged(sender, args);
				});
		}
		ObserveDrawingVisibility();
		UpdateDrawingVisibility(true);
	}

	void EditorBaseControl::OnUnloaded(IInspectable const &/*sender*/, DUX::RoutedEventArgs const &/*args*/)
	{
		if (IsFinalized()) return;
		_isLoaded = false;

		if (IsLoadedCompat())
		{
			return;
		}

		// Revoke the source actually selected at load, including a display
		// fallback on a platform that supports nullable XamlRoot.
		_xamlRootChangedRevoker.revoke();
		_dpiChangedRevoker.revoke();

		// Own the resources needed by independent cleanup even if a platform
		// call throws or a callback releases the control. Every cleanup call
		// has an explicit noexcept contract; the original error still escapes.
		struct CompleteUnloadCleanup {
			std::shared_ptr<::WinUIEditor::MainWrapper> wrapper;
			winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> scintilla;
			~CompleteUnloadCleanup() noexcept {
				wrapper->ClearScrollStarted();
				scintilla->CancelPopups();
				wrapper->ReleaseAutocompletePopup();
			}
		} cleanup{ _wrapper, _scintilla };
		StopObservingDrawingVisibility();
		_drawingVisible = false;
		_scintilla->SetVisibleLayoutRetention(false);
		_scintilla->StopTimers();
	}

	void EditorBaseControl::OnLosingFocus(Windows::Foundation::IInspectable const &/*sender*/, DUX::Input::LosingFocusEventArgs const &args)
	{
		if (IsFinalized()) return;
		const auto newFocusedElement{ args.NewFocusedElement() };
		if (!newFocusedElement || !_scintilla->IsAutoCompleteActive())
		{
			return;
		}

		DependencyObject object{ newFocusedElement };
		do
		{
			if (object.try_as<AutocompletionControl>())
			{
				args.Cancel(true);
				return;
			}
			object = VisualTreeHelper::GetParent(object);
		} while (object);
	}

	bool EditorBaseControl::IsLoadedCompat() const
	{
		if (_hasIsLoaded)
		{
			return IsLoaded();
		}
		else
		{
			return _isLoaded;
		}
	}

	bool EditorBaseControl::IsDrawingVisible() const noexcept
	{
		try
		{
			if (IsFinalized() || !IsLoadedCompat()) return false;
			DependencyObject object{ *this };
			while (object)
			{
				if (const auto element = object.try_as<UIElement>(); element && element.Visibility() != Visibility::Visible)
					return false;
				object = VisualTreeHelper::GetParent(object);
			}
			return true;
		}
		catch (winrt::hresult_error const &)
		{
			return false;
		}
	}

	void EditorBaseControl::ObserveDrawingVisibility()
	{
		StopObservingDrawingVisibility();
		const auto property = UIElement::VisibilityProperty();
		const auto changed = [weak = get_weak()](DependencyObject const &, DependencyProperty const &) {
			if (auto self = weak.get(); self && !self->IsFinalized()) {
				self->_drawingVisibilityDirty = true;
				// Collapsed controls need not get another LayoutUpdated callback.
				self->UpdateVisibleLayoutRetention();
			}
		};
		for (DependencyObject object{ *this }; object; object = VisualTreeHelper::GetParent(object))
		{
			if (auto element = object.try_as<UIElement>())
			{
				_visibilityCallbacks.emplace_back(winrt::make_weak(element), 0);
				try
				{
					_visibilityCallbacks.back().second = element.RegisterPropertyChangedCallback(property, changed);
				}
				catch (...)
				{
					_visibilityCallbacks.pop_back();
					throw;
				}
			}
		}
	}

	void EditorBaseControl::StopObservingDrawingVisibility() noexcept
	{
		_drawingVisibilityDirty = false;
		for (auto const &[reference, token] : _visibilityCallbacks)
		{
			try
			{
				if (auto element = reference.get())
					element.UnregisterPropertyChangedCallback(UIElement::VisibilityProperty(), token);
			}
			catch (winrt::hresult_error const &) {}
		}
		_visibilityCallbacks.clear();
	}

	void EditorBaseControl::UpdateVisibleLayoutRetention() noexcept
	{
		bool retain = IsDrawingVisible();
		if (retain && _hasXamlRoot) {
			try {
				if (const auto root = XamlRoot()) retain = root.IsHostVisible();
			}
			catch (winrt::hresult_error const &) {
				retain = false;
			}
		}
		if (_scintilla->SetVisibleLayoutRetention(retain) &&
			_vsisNative && _wrapper->Width() > 0 && _wrapper->Height() > 0)
			_vsisNative->Invalidate(RECT{ 0, 0, _wrapper->Width(), _wrapper->Height() });
	}

	void EditorBaseControl::UpdateDrawingVisibility(bool force)
	{
		UpdateVisibleLayoutRetention();
		const bool visible = IsDrawingVisible();
		if (!force && _drawingVisible == visible) return;
		// Publish the transition before timer or invalidation callbacks can reenter.
		_drawingVisible = visible;
		if (visible)
		{
			_scintilla->ResumeIdleWork();
			// A retained tab can become visible without another Loaded/SizeChanged.
			// Repaint its pixels without invalidating retained style/wrap caches.
			if (_vsisNative && _wrapper->Width() > 0 && _wrapper->Height() > 0)
				_vsisNative->Invalidate(RECT{ 0, 0, _wrapper->Width(), _wrapper->Height() });
		}
		else
		{
			_scintilla->StopTimers();
		}
	}

	void EditorBaseControl::DisplayInformation_DpiChanged(DisplayInformation const &sender, IInspectable const &/*args*/)
	{
		UpdateDpi(static_cast<float>(sender.RawPixelsPerViewPixel()));
	}

	void EditorBaseControl::XamlRoot_Changed(DUX::XamlRoot const &sender, XamlRootChangedEventArgs const &/*args*/)
	{
		UpdateDpi(static_cast<float>(sender.RasterizationScale()));
		UpdateVisibleLayoutRetention();
	}

	void EditorBaseControl::UpdateDpi(float dpiScale)
	{
		if (IsFinalized() || !std::isfinite(dpiScale) || dpiScale <= 0) return;
		if (_dpiScale != dpiScale)
		{
			_wrapper->LogicalDpi(dpiScale * 96);
			_dpiScale = dpiScale;
			_viewportGeometryDirty = true;
			_scintilla->DpiChanged();
			_dpiChangedEvent(*this, dpiScale);
			// A DPI change need not change the target's DIP dimensions or raise
			// SizeChanged. Refresh its backing pixels and schedule the geometry event.
			if (const auto target{ GetTemplateChild(L"ImageTarget").try_as<FrameworkElement>() })
			{
				UpdateSurfaceSize({ static_cast<float>(target.ActualWidth()), static_cast<float>(target.ActualHeight()) });
			}
			InvalidateArrange();
		}
	}

	void EditorBaseControl::LoadLocalizedContextMenuResources()
	{
		// Find Windows.UI.Xaml.dll or Microsoft.ui.xaml.dll by pointer address of vtable
		// Not using name because Microsoft.ui.xaml.dll could be ambiguous for a process
		// that loads both WinUI 2 and WinUI 3

		const MuiResourceLoader xamlMuiResourceLoader{ this->try_as<IInspectable>() };

		_textCommandLabelUndo = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelUndo, L"Undo");
		_textCommandLabelRedo = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelRedo, L"Redo");
		_textCommandLabelCut = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelCut, L"Cut");
		_textCommandLabelCopy = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelCopy, L"Copy");
		_textCommandLabelPaste = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelPaste, L"Paste");
		_textCommandLabelSelectAll = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelSelectAll, L"Select All");
		_textCommandLabelDelete = xamlMuiResourceLoader.GetString(XamlTextCommand::LabelDelete, L"Delete");
	}

	void EditorBaseControl::AddContextMenuItems(MenuFlyout const &menu)
	{
		if (IsFinalized()) return;
		const auto clicked = [weak = get_weak()](auto const &sender, auto const &args)
		{
			if (const auto self = weak.get(); self && !self->IsFinalized()) self->ContextMenuItem_Click(sender, args);
		};
		if (!_localizedContextMenuResourcesLoaded)
		{
			LoadLocalizedContextMenuResources();
			_localizedContextMenuResourcesLoaded = true;
		}

		const auto writable{ !static_cast<bool>(_scintilla->WndProc(Scintilla::Message::GetReadOnly, 0, 0)) };
		const auto selection{ !static_cast<bool>(_scintilla->WndProc(Scintilla::Message::GetSelectionEmpty, 0, 0)) };

		const MenuFlyoutItem undoItem{};
		undoItem.Text(_textCommandLabelUndo);
		undoItem.Icon(SymbolIcon{ Symbol::Undo });
		undoItem.Tag(box_value(ScintillaMessage::Undo));
		undoItem.IsEnabled(_scintilla->WndProc(Scintilla::Message::CanUndo, 0, 0));
		undoItem.Click(clicked);
		menu.Items().Append(undoItem);

		const MenuFlyoutItem redoItem{};
		redoItem.Text(_textCommandLabelRedo);
		redoItem.Icon(SymbolIcon{ Symbol::Redo });
		redoItem.Tag(box_value(ScintillaMessage::Redo));
		redoItem.IsEnabled(_scintilla->WndProc(Scintilla::Message::CanRedo, 0, 0));
		redoItem.Click(clicked);
		menu.Items().Append(redoItem);

		menu.Items().Append(MenuFlyoutSeparator{});

		const MenuFlyoutItem cutItem{};
		cutItem.Text(_textCommandLabelCut);
		cutItem.Icon(SymbolIcon{ Symbol::Cut });
		cutItem.Tag(box_value(ScintillaMessage::Cut));
		cutItem.IsEnabled(writable && selection);
		cutItem.Click(clicked);
		menu.Items().Append(cutItem);

		const MenuFlyoutItem copyItem{};
		copyItem.Text(_textCommandLabelCopy);
		copyItem.Icon(SymbolIcon{ Symbol::Copy });
		copyItem.Tag(box_value(ScintillaMessage::Copy));
		copyItem.IsEnabled(selection);
		copyItem.Click(clicked);
		menu.Items().Append(copyItem);

		const MenuFlyoutItem pasteItem{};
		pasteItem.Text(_textCommandLabelPaste);
		pasteItem.Icon(SymbolIcon{ Symbol::Paste });
		pasteItem.Tag(box_value(ScintillaMessage::Paste));
		pasteItem.IsEnabled(_scintilla->WndProc(Scintilla::Message::CanPaste, 0, 0));
		pasteItem.Click(clicked);
		menu.Items().Append(pasteItem);

		const MenuFlyoutItem deleteItem{};
		deleteItem.Text(_textCommandLabelDelete);
		deleteItem.Icon(SymbolIcon{ Symbol::Delete });
		deleteItem.Tag(box_value(ScintillaMessage::Clear));
		deleteItem.IsEnabled(writable && selection);
		deleteItem.Click(clicked);
		menu.Items().Append(deleteItem);

		menu.Items().Append(MenuFlyoutSeparator{});

		const MenuFlyoutItem selectAllItem{};
		selectAllItem.Text(_textCommandLabelSelectAll);
		selectAllItem.Icon(SymbolIcon{ Symbol::SelectAll });
		selectAllItem.Tag(box_value(ScintillaMessage::SelectAll));
		selectAllItem.Click(clicked);
		menu.Items().Append(selectAllItem);
	}

	bool EditorBaseControl::ShowContextMenu(UIElement const &targetElement, Point const &point)
	{
		if (IsFinalized()) return false;
		if (_scintilla->ShouldShowContextMenu(Point{ point.X * _dpiScale, point.Y * _dpiScale }))
		{
			// Hosts can supply their own editor menu with app-specific commands.
			if (const auto hostMenu{ ContextFlyout().try_as<MenuFlyout>() })
			{
				hostMenu.ShowAt(targetElement, point);
				return true;
			}

			const MenuFlyout menu{};
			AddContextMenuItems(menu);
			menu.ShowAt(targetElement, point);
			return true;
		}
		return false;
	}

	bool EditorBaseControl::ShowContextMenuAtCurrentPosition()
	{
		if (IsFinalized()) return false;
		if (auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<UIElement>() }) // Todo: Store this
		{
			const auto pos{ _scintilla->WndProc(Scintilla::Message::GetCurrentPos, 0, 0) };
			return ShowContextMenu(imageTarget, Point{
				_scintilla->WndProc(Scintilla::Message::PointXFromPosition, 0, pos) / _dpiScale,
				(_scintilla->WndProc(Scintilla::Message::PointYFromPosition, 0, pos) + _scintilla->WndProc(Scintilla::Message::TextHeight, 0, 0)) / _dpiScale
				});
		}
		return false;
	}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	Scintilla::sptr_t EditorBaseControl::ProbePopupSurfaceContracts()
	{
		const auto require = [](bool valid, char const *message) { if (!valid) throw std::runtime_error(message); };
		{
			const auto previous = _wrapper->VsisNative();
			require(static_cast<bool>(previous), "The surface replacement fixture requires its actual mounted editor surface.");
			const auto first = make_self<SurfaceRegistrationProbe>();
			const auto second = make_self<SurfaceRegistrationProbe>();
			struct RestoreSurface {
				std::shared_ptr<::WinUIEditor::MainWrapper> wrapper;
				com_ptr<::IVirtualSurfaceImageSourceNative> previous;
				com_ptr<::IVirtualSurfaceUpdatesCallbackNative> callback;
				com_ptr<SurfaceRegistrationProbe> first;
				~RestoreSurface() noexcept {
					first->detachResult = S_OK;
					try { wrapper->VsisNative(previous); previous->RegisterForUpdatesNeeded(callback.get()); } catch (...) {}
				}
			} restore{_wrapper, previous, _scintilla.as<::IVirtualSurfaceUpdatesCallbackNative>(), first};
			first->RegisterForUpdatesNeeded(restore.callback.get());
			_wrapper->VsisNative(first.as<::IVirtualSurfaceImageSourceNative>());
			Scintilla::Internal::Window probeWindow;
			probeWindow = static_cast<::WinUIEditor::Wrapper *>(_wrapper.get());
			const Scintilla::Internal::PRectangle dirty{0, 0, 1, 1};
			first->failThrough = 1;
			require(probeWindow.InvalidateRectangle(dirty) && first->invalidations == 2,
				"A transient dirty rectangle failure needs a retry.");
			first->failThrough = 4;
			require(!probeWindow.InvalidateRectangle(dirty) && first->invalidations == 4,
				"Two failed attempts must not report a pending redraw.");
			require(probeWindow.InvalidateRectangle(dirty) && first->invalidations == 5,
				"Successful invalidations must be submitted once.");
			const auto generation = _wrapper->SurfaceGeneration();
			first->detachResult = E_ABORT;
			HRESULT failure = S_OK;
			try { _wrapper->VsisNative(second.as<::IVirtualSurfaceImageSourceNative>()); }
			catch (...) { failure = to_hresult(); }
			require(failure == E_ABORT && _wrapper->VsisNative() == first.as<::IVirtualSurfaceImageSourceNative>() &&
				_wrapper->SurfaceGeneration() == generation && first->callback,
				"A failed callback unregister published a replacement surface or lost the original registration.");
			first->detachResult = S_OK;
			_wrapper->VsisNative(second.as<::IVirtualSurfaceImageSourceNative>());
			require(!first->callback && first->detachCalls == 2 && _wrapper->VsisNative() == second.as<::IVirtualSurfaceImageSourceNative>() &&
				_wrapper->SurfaceGeneration() == generation + 1,
				"Replacing a surface failed to unregister its old callback exactly before publication.");
			for (const HRESULT detachFailure : {E_ABORT, E_FAIL, RPC_E_DISCONNECTED})
			{
				for (const bool nullSetter : {false, true})
				{
					auto retiring = make_self<SurfaceRegistrationProbe>();
					const auto weak = retiring->get_weak();
					retiring->RegisterForUpdatesNeeded(restore.callback.get());
					_wrapper->VsisNative(retiring.as<::IVirtualSurfaceImageSourceNative>());
					const auto retiringGeneration = _wrapper->SurfaceGeneration();
					retiring->detachResult = detachFailure;
					if (nullSetter) _wrapper->VsisNative(nullptr);
					else _wrapper->RetireSurface();
					require(!_wrapper->VsisNative() && !_wrapper->SisNativeWithD2D() &&
						_wrapper->SurfaceGeneration() == retiringGeneration + 1 && retiring->detachCalls == 1 && retiring->callback,
						"Failed native unregistration must still retire both owning surface interfaces without throwing.");
					retiring = nullptr;
					require(!weak.get(), "Surface retirement retained a wrapper/callback/core reference cycle after a detach failure.");
				}
			}
		}
		for (const HRESULT detachFailure : {E_ABORT, E_FAIL, RPC_E_DISCONNECTED})
		{
			const auto retiringOwner = make_self<implementation::EditorBaseControl>();
			auto retiringSurface = make_self<SurfaceRegistrationProbe>();
			const auto weak = retiringSurface->get_weak();
			retiringSurface->RegisterForUpdatesNeeded(retiringOwner->_scintilla.as<::IVirtualSurfaceUpdatesCallbackNative>().get());
			retiringOwner->_wrapper->VsisNative(retiringSurface.as<::IVirtualSurfaceImageSourceNative>());
			retiringSurface->detachResult = detachFailure;
			// This is the actual noexcept caller that previously terminated after
			// the newly throwing null setter. It owns no popup or mounted surface.
			retiringOwner->FinalizeUIResources();
			require(retiringOwner->IsFinalized() && !retiringOwner->_wrapper->VsisNative() &&
				!retiringOwner->_wrapper->SisNativeWithD2D() && !retiringOwner->HasTextStoreLock(),
				"Actual owner finalization must complete despite a failed native callback unregister.");
			retiringSurface = nullptr;
			require(!weak.get(), "Actual owner finalization retained its failed-registration surface.");
		}
		{
			struct RestoreDpi { EditorBaseControl &owner; float value; ~RestoreDpi() noexcept {
				try { owner._call->AutoCCancel(); owner.UpdateDpi(value); } catch (...) {}
			} } restore{*this, _dpiScale};
			UpdateDpi(1.0f);
			_call->AutoCShow(0, "alpha beta");
			const auto first = _wrapper->AutocompleteForDiagnostics();
			const auto popup = _wrapper->AutocompletePopupForDiagnostics();
			require(first && first->LogicalDpi() == 96.0f, "The autocomplete DPI fixture did not create its initial child at scale1.");
			_call->AutoCCancel();
			UpdateDpi(2.0f);
			_call->AutoCShow(0, "gamma delta");
			const auto second = _wrapper->AutocompleteForDiagnostics();
			require(second == first && _wrapper->AutocompletePopupForDiagnostics() == popup && second->LogicalDpi() == 192.0f,
				"A genuinely reused autocomplete popup/child retained its previous logical DPI.");
			if (_hasXamlRoot) require(popup.XamlRoot() == XamlRoot(), "A reused popup must use its current owner's XamlRoot.");
		}
		{
			// Construct the partial-initialization state directly: the wrapper
			// owns a live popup while Scintilla has no list window to cancel.
			const auto partial = make_self<implementation::EditorBaseControl>();
			const auto child = partial->_wrapper->CreateAutocompletionWindow();
			const auto popup = partial->_wrapper->AutocompletePopupForDiagnostics();
			if (const auto root = _hasXamlRoot ? XamlRoot() : nullptr) popup.XamlRoot(root);
			popup.Tag(box_value(true));
			popup.IsOpen(true);
			require(!partial->_call->AutoCActive() && popup.IsOpen(), "The partial-popup fixture did not establish its intended visual state.");
			partial->FinalizeUIResources();
			require(!popup.IsOpen() && !unbox_value<bool>(popup.Tag()) && !partial->_wrapper->AutocompletePopupForDiagnostics(),
				"Normal owner finalization discarded a partial popup before clearing its live visual state.");
		}
		for (const bool withDisplay : {false, true})
		{
			// Exercise the real handlers with a deliberately nullable root. The
			// compatibility load flag shapes this diagnostic; no OS Loaded race is claimed.
			const auto rootless = make_self<implementation::EditorBaseControl>();
			rootless->_hasIsLoaded = false;
			rootless->_hasXamlRoot = true;
			rootless->_displayInformation = withDisplay ? DisplayInformation::GetForCurrentView() : nullptr;
			require(!rootless->XamlRoot(), "The nullable-root fixture was unexpectedly parented.");
			rootless->OnLoaded(nullptr, nullptr);
			require(rootless->_dpiScale == static_cast<float>(withDisplay ? rootless->_displayInformation.RawPixelsPerViewPixel() : 1.0) &&
				!rootless->_xamlRootChangedRevoker && static_cast<bool>(rootless->_dpiChangedRevoker) == withDisplay,
				"A root-capable nullable load did not choose the available display fallback safely.");
			rootless->OnUnloaded(nullptr, nullptr);
			require(!rootless->_xamlRootChangedRevoker && !rootless->_dpiChangedRevoker,
				"Unloading a root-capable fallback left its actual DPI subscription active.");
			rootless->FinalizeUIResources();
		}
		// Public off-tree creation is a robust-ownership regression, not proof
		// that the previous platform Popup implementation immediately freed it.
		const auto detached = make_self<implementation::EditorBaseControl>();
		require(!detached->IsLoadedCompat(), "The off-tree call-tip fixture was unexpectedly mounted.");
		const auto editor = detached->Editor();
		editor.CallTipShow(0, L"off-tree call tip");
		require(detached->_scintilla->OwnsCallTipForDiagnostics() && editor.CallTipActive(),
			"Public off-tree CallTipShow failed to retain its native platform wrapper.");
		editor.CallTipCancel();
		require(!editor.CallTipActive() && !detached->_scintilla->CallTipForDiagnostics(),
			"Off-tree cancellation retained an active native call-tip handle.");
		detached->FinalizeUIResources();
		return 1;
	}

	Windows::Foundation::IAsyncAction EditorBaseControl::ProbeAutocompleteCallbackDurationAsync()
	{
		auto lifetime = get_strong(); // Pins this primary bridge, never the secondary target.
		const auto require = [](bool condition, char const *message) { if (!condition) throw std::runtime_error(message); };
		const auto host = DUX::Window::Current().Content().try_as<DUXC::Panel>();
		require(static_cast<bool>(host), "The secondary callback fixture requires the existing panel host.");
		const DUXC::Grid holder{};
		holder.Width(200); holder.Height(100);
		WinUIEditor::EditorBaseControl target = make<implementation::EditorBaseControl>();
		target.Width(200); target.Height(100); target.IsHitTestVisible(false);
		holder.Children().Append(target);
		host.Children().Append(holder);
		struct RemoveFixture
		{
			DUXC::Panel host;
			DUXC::Grid holder;
			WinUIEditor::EditorBaseControl &target;
			~RemoveFixture() noexcept {
				try {
					if (target) target.Editor().PrivateLexerCall(0x4e50000b, 0);
					holder.Children().Clear();
					uint32_t index = 0;
					if (host.Children().IndexOf(holder, index)) host.Children().RemoveAt(index);
				} catch (...) {}
			}
		} cleanup{host, holder, target};
		const auto deadline = ::GetTickCount64() + 10000;
		const auto readySignal = CreateDiagnosticSignal();
		auto readyLoaded = target.Loaded(winrt::auto_revoke, [readySignal](auto const &, auto const &) { ::SetEvent(readySignal->get()); });
		auto readySize = target.SizeChanged(winrt::auto_revoke, [readySignal](auto const &, auto const &) { ::SetEvent(readySignal->get()); });
		while (!target.IsLoaded() || target.ActualWidth() <= 0 || target.ActualHeight() <= 0)
		{
			require(::GetTickCount64() < deadline, "The secondary autocomplete target never actually loaded.");
			co_await WaitForDiagnosticSignalAsync(readySignal, deadline);
		}
		readyLoaded.revoke();
		readySize.revoke();
		const auto editor = target.Editor(); // This projection owns only a weak target reference.
		const auto targetImplementation = get_self<implementation::EditorBaseControl>(target);
		const auto weakOwner = targetImplementation->get_weak();
		const auto weakCore = targetImplementation->_scintilla->get_weak();
		struct Observation
		{
			unsigned int selections{}, continuations{};
			bool ownerExpired{}, coreAlive{}, retired{}, active{};
			uint64_t revision{};
			unsigned long ownerReferencesAfterDrop{};
		};
		const auto observed = std::make_shared<Observation>();
		targetImplementation->_scintilla->DiagnosticListNotifyCompletion = [observed, weakOwner, weakCore](bool retired, bool active, uint64_t revision) {
			++observed->continuations;
			observed->ownerExpired = !weakOwner.get();
			observed->coreAlive = static_cast<bool>(weakCore.get());
			observed->retired = retired; observed->active = active; observed->revision = revision;
		};
		bool releaseOwner = false;
		auto selected = editor.AutoCSelection(winrt::auto_revoke, [&, observed, holder](auto const &, auto const &) {
			++observed->selections;
			if (!releaseOwner) return;
			const auto unknown = winrt::get_unknown(target);
			targetImplementation->FinalizeUIResources();
			holder.Children().Clear();
			target = nullptr;
			// Notification delivery still pins the owner here; record extra XAML
			// references without retaining another owner across the continuation.
			unknown->AddRef();
			observed->ownerReferencesAfterDrop = unknown->Release();
		});
		editor.SetText(L"source"); editor.SetSel(0, 0);
		editor.AutoCShow(0, L"alpha beta"); editor.AutoCSelect(L"alpha");
		{
			const auto popup = targetImplementation->_wrapper->AutocompletePopupForDiagnostics();
			const auto child = popup.Child().as<WinUIEditor::AutocompletionControl>();
			// Dispatch after the target's public call has returned; only this
			// retained actual child supplies the same user double-click path.
			get_self<implementation::AutocompletionControl>(child)->Wrapper()->NotifyDoubleClick();
		}
		require(observed->selections == 1 && observed->continuations == 1 && !observed->ownerExpired &&
			observed->coreAlive && !observed->retired && !observed->active && editor.GetText(editor.Length()) == L"alphasource",
			"The actual child callback must first complete a normal public AutoCSelection and insertion.");
		editor.SetText(L"source"); editor.SetSel(0, 0);
		editor.AutoCShow(0, L"alpha beta"); editor.AutoCSelect(L"alpha");
		const auto revision = editor.DocumentRevision();
		const auto popup = targetImplementation->_wrapper->AutocompletePopupForDiagnostics();
		const auto child = popup.Child().as<WinUIEditor::AutocompletionControl>();
		releaseOwner = true;
		get_self<implementation::AutocompletionControl>(child)->Wrapper()->NotifyDoubleClick();
		selected.revoke();
		const bool coreExpiredAfterReturn = !weakCore.get();
		if (!(observed->selections == 2 && observed->continuations == 2 && observed->ownerExpired && observed->coreAlive &&
			observed->retired && !observed->active && observed->revision == revision && coreExpiredAfterReturn && !weakOwner.get()))
			throw std::runtime_error("Secondary autocomplete callback tuple: selections=" + std::to_string(observed->selections) +
				", continuations=" + std::to_string(observed->continuations) + ", ownerExpiredAtContinuation=" + std::to_string(observed->ownerExpired) +
				", coreAliveAtContinuation=" + std::to_string(observed->coreAlive) + ", retired=" + std::to_string(observed->retired) +
				", active=" + std::to_string(observed->active) + ", expectedRevision=" + std::to_string(revision) +
				", actualRevision=" + std::to_string(observed->revision) + ", coreExpiredAfterReturn=" + std::to_string(coreExpiredAfterReturn) +
				", ownerReferencesInNotification=" + std::to_string(observed->ownerReferencesAfterDrop));
		get_self<implementation::AutocompletionControl>(child)->Wrapper()->NotifyDoubleClick();
		get_self<implementation::AutocompletionControl>(child)->Wrapper()->NotifySelectionChange();
		require(observed->selections == 2 && observed->continuations == 2,
			"A retained retired child dispatched another callback after its owner and native core expired.");
	}

	Windows::Foundation::IAsyncAction EditorBaseControl::ProbeCallTipWorkerReleaseAsync()
	{
		auto lifetime = get_strong();
		const auto owner = winrt::apartment_context{};
		const DWORD ownerThread = ::GetCurrentThreadId();
		const auto require = [](bool condition, char const *message) { if (!condition) throw std::runtime_error(message); };
		struct Observation
		{
			std::atomic<DWORD> destructionThread{}, owningThread{}, lastReleaseThread{};
			std::atomic<bool> disconnected{};
			bool unloaded{};
		};
		const auto observed = std::make_shared<Observation>();
		const auto destroyedSignal = CreateDiagnosticSignal();
		const auto previousWindow = _scintilla->CallTipForDiagnostics();
		require(previousWindow && _call->CallTipActive(), "The worker-release fixture must start through public CallTipShow.");
		const auto popup = previousWindow->PopupForDiagnostics();
		require(static_cast<bool>(popup), "The actual call-tip window must still own its popup.");
		auto child = popup.Child().as<WinUIEditor::CallTipControl>();
		get_self<implementation::CallTipControl>(child)->DiagnosticDestruction = [observed, destroyedSignal](DWORD destroyed, DWORD owning, DWORD released, bool disconnected) {
			observed->owningThread.store(owning);
			observed->lastReleaseThread.store(released);
			observed->disconnected.store(disconnected);
			observed->destructionThread.store(destroyed);
			::SetEvent(destroyedSignal->get());
		};
		const auto deadline = ::GetTickCount64() + 10000;
		const auto loadedSignal = CreateDiagnosticSignal();
		auto loaded = child.Loaded(winrt::auto_revoke, [loadedSignal](auto const &, auto const &) { ::SetEvent(loadedSignal->get()); });
		while (!child.IsLoaded())
		{
			if (::GetTickCount64() >= deadline)
			{
				std::ostringstream detail;
				detail << "The actual call-tip child never reached its loaded precondition. state:";
				try
				{
					const auto root = _hasXamlRoot ? XamlRoot() : nullptr;
					const auto popupRoot = _hasXamlRoot ? popup.XamlRoot() : nullptr;
					const auto childRoot = _hasXamlRoot ? child.XamlRoot() : nullptr;
					const auto parent = DUX::Media::VisualTreeHelper::GetParent(child);
					const auto lifecycle = get_self<implementation::CallTipControl>(child);
					detail << " ownerLoaded=" << IsLoadedCompat() << " ownerVisible=" << IsDrawingVisible()
						<< " ownerSize=" << ActualWidth() << ',' << ActualHeight()
						<< " ownerRoot=" << static_cast<bool>(root) << " hostVisible=" << (root && root.IsHostVisible())
						<< " popupOpen=" << popup.IsOpen() << " popupVisible=" << static_cast<int>(popup.Visibility())
						<< " popupLoaded=" << popup.IsLoaded() << " popupSize=" << popup.ActualWidth() << ',' << popup.ActualHeight()
						<< " popupRoot=" << static_cast<bool>(popupRoot) << " popupSameRoot=" << (root == popupRoot)
						<< " popupOffset=" << popup.HorizontalOffset() << ',' << popup.VerticalOffset()
						<< " childLoaded=" << child.IsLoaded() << " childToolTipOpen=" << child.IsOpen()
						<< " childVisible=" << static_cast<int>(child.Visibility())
						<< " childSize=" << child.ActualWidth() << ',' << child.ActualHeight()
						<< " childRequestedSize=" << child.Width() << ',' << child.Height()
						<< " childRoot=" << static_cast<bool>(childRoot) << " childSameRoot=" << (root == childRoot)
						<< " childParent=" << (parent ? winrt::to_string(winrt::get_class_name(parent)) : "null")
						<< " childTemplate=" << static_cast<bool>(child.Template())
						<< " loadedCalls=" << lifecycle->DiagnosticLoadedCalls << " unloadedCalls=" << lifecycle->DiagnosticUnloadedCalls
						<< " templateCalls=" << lifecycle->DiagnosticTemplateCalls
						<< " surface=" << static_cast<bool>(previousWindow->VsisNative())
						<< " nativeSize=" << previousWindow->Width() << ',' << previousWindow->Height()
						<< " nativeActive=" << _call->CallTipActive();
				}
				catch (winrt::hresult_error const &error) { detail << " getterHRESULT=0x" << std::hex << static_cast<unsigned long>(error.code()); }
				throw std::runtime_error(detail.str());
			}
			co_await WaitForDiagnosticSignalAsync(loadedSignal, deadline);
		}
		loaded.revoke();
		const auto oldWrapper = get_self<implementation::CallTipControl>(child)->Wrapper();
		const auto oldSurfaceCallback = make_self<Scintilla::Internal::CallTipCallback>(oldWrapper, _scintilla);
		const auto oldSurfaceGeneration = oldWrapper->SurfaceGeneration();
		get_self<implementation::CallTipControl>(child)->ProbeSurfaceSizing();
		require(oldWrapper->SurfaceGeneration() > oldSurfaceGeneration && _scintilla->IsActiveCallTip(oldWrapper.get()),
			"A repeated actual call-tip template must replace its surface while preserving active window identity.");
		const auto beforeRetemplateDraw = _scintilla->DiagnosticCallTipSurfaceEntries;
		require(oldSurfaceCallback.as<::IVirtualSurfaceUpdatesCallbackNative>()->UpdatesNeeded() == S_OK,
			"A retained superseded call-tip surface callback failed to retire quietly.");
		oldSurfaceCallback->DrawForDiagnostics({0, 0, 1, 1});
		require(_scintilla->DiagnosticCallTipSurfaceEntries == beforeRetemplateDraw,
			"A superseded surface callback entered drawing against its wrapper's new surface.");
		const auto unloadedSignal = CreateDiagnosticSignal();
		auto unloaded = child.Unloaded(winrt::auto_revoke, [observed, unloadedSignal](auto const &, auto const &) {
			observed->unloaded = true;
			::SetEvent(unloadedSignal->get());
		});
		_call->CallTipCancel();
		popup.Child(nullptr); // Only the UI touches XAML; keep the projected child itself.
		while (!observed->unloaded)
		{
			require(::GetTickCount64() < deadline, "The actual call-tip child did not unload before worker reference release.");
			co_await WaitForDiagnosticSignalAsync(unloadedSignal, deadline);
		}
		unloaded.revoke();
		_call->CallTipShow(0, "replacement call tip");
		const auto replacementWindow = _scintilla->CallTipForDiagnostics();
		require(replacementWindow && replacementWindow != previousWindow && _call->CallTipActive(),
			"The old child must retire while a distinct replacement call tip remains active.");
		unsigned int clicks = 0;
		auto clicked = _editorWrapper.CallTipClick(winrt::auto_revoke, [&](auto const &, auto const &) { ++clicks; });
		const auto beforeStaleInput = _scintilla->DiagnosticCallTipInputEntries;
		_scintilla->HandleCallTipClick(oldWrapper.get(), {-1, -1});
		_scintilla->HandleCallTipPointerMove(oldWrapper.get(), {-1, -1});
		require(clicks == 0 && _scintilla->DiagnosticCallTipInputEntries == beforeStaleInput,
			"An old retained call-tip child entered input or emitted a click for its replacement.");
		const auto beforeStaleDraw = _scintilla->DiagnosticCallTipSurfaceEntries;
		require(oldSurfaceCallback.as<::IVirtualSurfaceUpdatesCallbackNative>()->UpdatesNeeded() == S_OK,
			"A canceled old call-tip draw callback did not retire quietly.");
		oldSurfaceCallback->DrawForDiagnostics({0, 0, 1, 1});
		require(_scintilla->DiagnosticCallTipSurfaceEntries == beforeStaleDraw,
			"An old retained call-tip surface entered drawing after replacement.");
		_scintilla->HandleCallTipClick(replacementWindow, {-1, -1});
		require(clicks == 1 && _scintilla->DiagnosticCallTipInputEntries == beforeStaleInput + 1,
			"The current call-tip must still deliver exactly one ordinary click notification.");
		clicked.revoke();
		struct CancelReplacement
		{
			std::shared_ptr<Scintilla::ScintillaCall> call;
			DWORD thread;
			~CancelReplacement() noexcept { if (::GetCurrentThreadId() == thread) { try { call->CallTipCancel(); } catch (...) {} } }
		} cleanup{_call, ownerThread};
		const auto references = [&]() {
			const auto unknown = winrt::get_unknown(child);
			unknown->AddRef();
			return unknown->Release();
		};
		auto remainingReferences = references();
		while (remainingReferences != 1)
		{
			if (::GetTickCount64() >= deadline)
				throw std::runtime_error("XAML retained another outer COM reference; worker LAST-release not proved: refs=" + std::to_string(remainingReferences));
			co_await WaitForDiagnosticIdleAsync(Dispatcher(), deadline);
			remainingReferences = references();
		}
		const auto revision = _scintilla->DocumentRevision();
		const auto selection = _scintilla->SelectionRevision();
		co_await winrt::resume_background();
		const DWORD releaseThread = ::GetCurrentThreadId();
		child = nullptr; // Only the remaining projected COM reference is released on this worker.
		co_await owner;
		while (!observed->destructionThread.load())
		{
			require(::GetTickCount64() < deadline, "Owning-apartment call-tip destruction never completed after its worker release.");
			co_await WaitForDiagnosticSignalAsync(destroyedSignal, deadline);
		}
		if (!(releaseThread != ownerThread && observed->lastReleaseThread.load() == releaseThread &&
			observed->owningThread.load() == ownerThread && observed->destructionThread.load() == ownerThread && !observed->disconnected.load()))
			throw std::runtime_error("Call-tip last-reference/destruction threads: owner=" + std::to_string(ownerThread) +
				", worker=" + std::to_string(releaseThread) + ", observedOwner=" + std::to_string(observed->owningThread.load()) +
				", lastRelease=" + std::to_string(observed->lastReleaseThread.load()) + ", destruction=" + std::to_string(observed->destructionThread.load()) +
				", disconnected=" + std::to_string(observed->disconnected.load()));
		require(_scintilla->CallTipForDiagnostics() == replacementWindow && _call->CallTipActive() &&
			revision == _scintilla->DocumentRevision() && selection == _scintilla->SelectionRevision(),
			"Old child destruction detached a newer call-tip identity or changed the live editor.");
	}
#endif

	Scintilla::sptr_t EditorBaseControl::PublicWndProc(Scintilla::Message iMessage, Scintilla::uptr_t wParam, Scintilla::sptr_t lParam)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (iMessage == Scintilla::Message::PrivateLexerCall && wParam == 0x4e500010)
		{
			RequireLiveControl();
			auto file = ActiveJournalFile();
			if (!file || file->Faulted()) return 0;
			file->RecordFailure(HRESULT_FROM_WIN32(ERROR_DISK_FULL));
			return 1;
		}
		if (iMessage == Scintilla::Message::PrivateLexerCall && wParam == 0x4e50000c)
		{
			if (lParam == 0)
			{
				_diagnosticRetainedMenu = MenuFlyout{};
				AddContextMenuItems(_diagnosticRetainedMenu);
				const auto item = _diagnosticRetainedMenu.Items().GetAt(_diagnosticRetainedMenu.Items().Size() - 1).as<MenuFlyoutItem>();
				FinalizeUIResources();
				_diagnosticMenuSelection = _scintilla->SelectionRevision();
				const DUX::Automation::Peers::MenuFlyoutItemAutomationPeer peer{item};
				peer.GetPattern(DUX::Automation::Peers::PatternInterface::Invoke).as<DUX::Automation::Provider::IInvokeProvider>().Invoke();
				return 1;
			}
			if (lParam == 1)
			{
				const auto unchanged = IsFinalized() && _diagnosticMenuSelection == _scintilla->SelectionRevision();
				_diagnosticRetainedMenu = nullptr;
				return unchanged ? 1 : 0;
			}
			winrt::throw_hresult(E_INVALIDARG);
		}
		if (iMessage == Scintilla::Message::PrivateLexerCall && wParam == 0x4e50000f)
		{
			RequireLiveControl();
			if (lParam == 0 || lParam == 11) {
				_diagnosticUnlockCancellation = nullptr;
				_diagnosticCancelDuringUnlock = lParam == 11;
				_diagnosticFinalizeDuringUnlock = true;
				return 1;
			}
			if (lParam == 1)
			{
				for (const auto failure : {0, 1, 2})
					if (!_wrapper->ProbeAutocompleteCleanup(failure, false)) return 0;
				return _wrapper->ProbeAutocompleteCleanup(1, true) &&
					_wrapper->ProbeMouseCaptureCleanup(false) && _wrapper->ProbeMouseCaptureCleanup(true) ? 1 : 0;
			}
			if (lParam == 2)
			{
				using Peer = implementation::EditorBaseControlAutomationPeer;
				com_ptr<Peer> peer;
				winrt::weak_ref<Peer> weak;
				int calls = 0;
				bool release = false;
				const auto first = _editorWrapper.UpdateUI(auto_revoke, [&](auto const &, auto const &) {
					if (release) peer = nullptr;
				});
				peer = make_self<Peer>(*this);
				weak = peer->get_weak();
				struct ResetObserver { ~ResetObserver() { Peer::DiagnosticUpdateUI = {}; } } reset;
				Peer::DiagnosticUpdateUI = [&, target = peer.get()](Peer const *observed) {
					if (observed != target) return;
					if (!weak.get()) winrt::throw_hresult(E_ABORT);
					++calls;
				};
				Scintilla::NotificationData notification{};
				notification.nmhdr.code = Scintilla::Notification::UpdateUI;
				notification.updated = Scintilla::Update::Selection;
				get_self<implementation::Editor>(_editorWrapper)->ProcessEvent(&notification);
				if (calls != 1 || !weak.get()) return 0;
				release = true;
				get_self<implementation::Editor>(_editorWrapper)->ProcessEvent(&notification);
				return calls == 1 && !weak.get() ? 1 : 0;
			}
			if (lParam == 32) return ProbePopupSurfaceContracts();
			if (lParam == 33) return _scintilla->VisualTimersStoppedForDiagnostics() &&
				!_wrapper->HasScrollStartedForDiagnostics() && !_wrapper->AutocompletePopupForDiagnostics() &&
				!_scintilla->IsAutoCompleteActive() && !_scintilla->WndProc(Scintilla::Message::CallTipActive, 0, 0) &&
				_scintilla->CompletionWindowsRetiredForDiagnostics();
			if (lParam == 34) return !_wrapper->AutocompletePopupForDiagnostics();
			if (lParam == 30)
			{
				if (_diagnosticAutocompleteCallbackOperation && _diagnosticAutocompleteCallbackOperation.Status() == AsyncStatus::Started)
					winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				_diagnosticAutocompleteCallbackOperation = ProbeAutocompleteCallbackDurationAsync();
				return 1;
			}
			if (lParam == 31)
			{
				if (!_diagnosticAutocompleteCallbackOperation) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				if (_diagnosticAutocompleteCallbackOperation.Status() == AsyncStatus::Started) return 0;
				const auto operation = std::exchange(_diagnosticAutocompleteCallbackOperation, nullptr);
				operation.GetResults();
				return 1;
			}
			if (lParam == 8)
			{
				if (_diagnosticCallTipReleaseOperation && _diagnosticCallTipReleaseOperation.Status() == AsyncStatus::Started)
					winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				_diagnosticCallTipReleaseOperation = ProbeCallTipWorkerReleaseAsync();
				return 1;
			}
			if (lParam == 9)
			{
				if (!_diagnosticCallTipReleaseOperation) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				if (_diagnosticCallTipReleaseOperation.Status() == AsyncStatus::Started) return 0;
				const auto operation = std::exchange(_diagnosticCallTipReleaseOperation, nullptr);
				operation.GetResults();
				return 1;
			}
			if (lParam == 5)
			{
				_diagnosticRetainedCompletion = _wrapper->AutocompleteForDiagnostics();
				return _diagnosticRetainedCompletion && _call->AutoCActive() ? 1 : 0;
			}
			if (lParam == 6 || lParam == 7)
			{
				const auto previous = _diagnosticRetainedCompletion;
				if (!previous || !previous->RetiredForDiagnostics()) return 0;
				const auto revision = _scintilla->DocumentRevision();
				const auto selection = _scintilla->SelectionRevision();
				previous->NotifySelectionChange();
				previous->NotifyDoubleClick();
				if (revision != _scintilla->DocumentRevision() || selection != _scintilla->SelectionRevision()) return 0;
				if (lParam == 6) return !_wrapper->AutocompleteForDiagnostics() ? 1 : 0;
				const auto current = _wrapper->AutocompleteForDiagnostics();
				const bool replaced = current && current != previous && !current->RetiredForDiagnostics() && _call->AutoCActive();
				_diagnosticRetainedCompletion.reset();
				return replaced ? 1 : 0;
			}
			if (lParam == 3 || lParam == 4)
			{
				const auto child = _wrapper->AutocompleteForDiagnostics();
				const auto popup = _wrapper->AutocompletePopupForDiagnostics();
				if (!child || !popup || !popup.IsOpen() || !_call->AutoCActive()) return 0;
				const auto revision = _scintilla->DocumentRevision();
				const auto selection = _scintilla->SelectionRevision();
				child->Show(true); // Leave an actual queued visual update outstanding.
				if (lParam == 3) FinalizeUIResources();
				else
				{
					// Prepare the live test host before simulating an already closed apartment.
					_scintilla->StopTimers();
					FinalizeAfterApartmentClosed();
				}
				child->NotifySelectionChange();
				child->NotifyDoubleClick();
				child->Destroy();
				// This closed-apartment branch is a diagnostic simulation on live UI.
				// Close its retained XAML popup explicitly without changing Tag, then
				// verify the queued show cannot reopen it at the next dispatcher turn.
				popup.IsOpen(false);
				_diagnosticRetainedPopup = popup;
				return child->RetiredForDiagnostics() && _scintilla->CompletionWindowsRetiredForDiagnostics() &&
					revision == _scintilla->DocumentRevision() && selection == _scintilla->SelectionRevision() ? 1 : 0;
			}
			winrt::throw_hresult(E_INVALIDARG);
		}
		if (iMessage == Scintilla::Message::PrivateLexerCall && wParam == 0x4e50000b)
		{
			if (lParam == 0) FinalizeUIResources();
			if (lParam == 0 || lParam == 1)
				return _scintilla->WndProc(iMessage, 0x4e50000a, 8);
			if (lParam == 2) { UpdateDrawingVisibility(true); return 1; }
			if (lParam == 5) return IsFinalized() && _scintilla->CompletionWindowsRetiredForDiagnostics() ? 1 : 0;
			if (lParam == 4)
			{
				const auto popup = std::exchange(_diagnosticRetainedPopup, nullptr);
				return IsFinalized() && popup && !popup.IsOpen() && _scintilla->CompletionWindowsRetiredForDiagnostics() ? 1 : 0;
			}
			if (lParam == 3)
			{
				if (!IsFinalized()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				const auto documentRevision = _scintilla->DocumentRevision();
				const auto selectionRevision = _scintilla->SelectionRevision();
				const auto layoutState = _scintilla->LayoutActivityState();
				const auto width = _wrapper->Width(), height = _wrapper->Height();
				const auto dpi = _wrapper->LogicalDpi();
				// Exercise the real late layout/template and native input entries,
				// without manufacturing routed-event arguments or reviving an owner.
				OnApplyTemplate();
				UpdateDpi(_dpiScale * 2);
				UpdateSurfaceSize({static_cast<float>(width + 1), static_cast<float>(height + 1)});
				_scintilla->CharacterReceived(u'x');
				bool handled = false;
				_scintilla->KeyDown(VirtualKey::Back, VirtualKeyModifiers::None, false, &handled);
				_scintilla->PointerPressed({0, 0}, 0, VirtualKeyModifiers::None);
				_scintilla->PointerReleased({0, 0}, 0, VirtualKeyModifiers::None);
				_scintilla->PointerWheelChanged(-120, false, VirtualKeyModifiers::None);
				_scintilla->DpiChanged();
				_scintilla->SizeChanged(width, height);
				_scintilla->RestoreViewport(0, 0, 0, 0, false);
				if (_scintilla->IsViewportRestorePending()) return 0;
				_scintilla->SetVerticalViewport(0, 0);
				_scintilla->SetDisplayViewport(0, 0, 0);
				return !_vsisNative && !ShowContextMenuAtCurrentPosition() && !handled &&
					layoutState == _scintilla->LayoutActivityState() &&
					width == _wrapper->Width() && height == _wrapper->Height() && dpi == _wrapper->LogicalDpi() &&
					documentRevision == _scintilla->DocumentRevision() && selectionRevision == _scintilla->SelectionRevision() ? 1 : 0;
			}
			winrt::throw_hresult(E_INVALIDARG);
		}
#endif
#ifdef _DEBUG
		if (iMessage == Scintilla::Message::PrivateLexerCall)
		{
			// Existing debug-only fault-injection channel; no WinRT ABI additions.
			constexpr Scintilla::uptr_t FinalizeControl = 0x4E500003;
			constexpr Scintilla::uptr_t FinalizedDocumentLength = 0x4E500004;
			constexpr Scintilla::uptr_t NotifyFinalizedFocus = 0x4E500006;
			if (wParam == FinalizeControl) { FinalizeUIResources(); return 0; }
			if (wParam == FinalizedDocumentLength)
				return _scintilla->WndProc(Scintilla::Message::GetTextLength, 0, 0);
			if (wParam == NotifyFinalizedFocus)
				return _scintilla->WndProc(iMessage, wParam, lParam);
		}
#endif
		if (IsFinalized()) winrt::throw_hresult(RO_E_CLOSED);
		const auto result = _scintilla->WndProc(iMessage, wParam, lParam);
		switch (iMessage) {
		case Scintilla::Message::SetBidirectional:
		case Scintilla::Message::SetMarginWidthN:
		case Scintilla::Message::SetMarginLeft:
		case Scintilla::Message::SetMarginRight:
        case Scintilla::Message::SetWrapMode:
        case Scintilla::Message::SetWrapVisualFlags:
        case Scintilla::Message::SetWrapStartIndent:
        case Scintilla::Message::SetWrapIndentMode:
        case Scintilla::Message::StyleClearAll:
        case Scintilla::Message::StyleSetFont:
        case Scintilla::Message::StyleSetSize:
        case Scintilla::Message::StyleSetSizeFractional:
        case Scintilla::Message::StyleSetWeight:
        case Scintilla::Message::StyleSetItalic:
        case Scintilla::Message::SetZoom:
        case Scintilla::Message::SetExtraAscent:
        case Scintilla::Message::SetExtraDescent:
			_viewportGeometryDirty = true;
            // A text reflow can keep the same scroll offset and XAML bounds.
            // Arrange once so the coalesced geometry notification still wakes
            // consumers even when SCN_UPDATEUI carries no viewport change.
            InvalidateArrange();
			break;
		default: break;
		}
		return result;
	}

	int64_t EditorBaseControl::SendMessage(ScintillaMessage const &message, uint64_t wParam, int64_t lParam)
	{
		return PublicWndProc(static_cast<Scintilla::Message>(message), wParam, lParam);
	}

	void EditorBaseControl::StyleSetForeTransparent(int style, Scintilla::Internal::ColourRGBA color)
	{
		RequireLiveControl();
		_scintilla->StyleSetForeTransparent(style, color);
	}

	void EditorBaseControl::StyleSetBackTransparent(int style, Scintilla::Internal::ColourRGBA color)
	{
		RequireLiveControl();
		_scintilla->StyleSetBackTransparent(style, color);
	}

	void EditorBaseControl::InvalidateStyleRedraw()
	{
		RequireLiveControl();
		_scintilla->PublicInvalidateStyleRedraw();
	}

	void EditorBaseControl::StyleClearCustom()
	{
		RequireLiveControl();
		_scintilla->StyleClearCustom();
	}

	void EditorBaseControl::SetFoldMarginColorTransparent(bool useSetting, Scintilla::Internal::ColourRGBA back)
	{
		RequireLiveControl();
		_scintilla->SetFoldMarginColorTransparent(useSetting, back);
	}

	void EditorBaseControl::SetFoldMarginHiColorTransparent(bool useSetting, Scintilla::Internal::ColourRGBA fore)
	{
		RequireLiveControl();
		_scintilla->SetFoldMarginHiColorTransparent(useSetting, fore);
	}

	void EditorBaseControl::SetCallTipBackgroundColorTransparent(Scintilla::Internal::ColourRGBA color)
	{
		RequireLiveControl();
		_scintilla->SetCallTipBackgroundColorTransparent(color);
	}

	void EditorBaseControl::SetCallTipHoverColor(Scintilla::Internal::ColourRGBA color)
	{
		RequireLiveControl();
		_scintilla->SetCallTipHoverColor(color);
	}

	void EditorBaseControl::OnApplyTemplate()
	{
		if (IsFinalized()) return;
		__super::OnApplyTemplate();

		const VirtualSurfaceImageSource virtualSurfaceImageSource{ 0, 0, false };

		_wrapper->VsisNative(virtualSurfaceImageSource.as<::IVirtualSurfaceImageSourceNative>());
		_vsisNative = _wrapper->VsisNative();
		// This is a new, empty surface even when a reapplied template has the
		// same dimensions as its predecessor.
		try
		{
			_wrapper->Width(0);
			_wrapper->Height(0);
			_wrapper->CreateGraphicsDevices();
			check_hresult(_vsisNative->RegisterForUpdatesNeeded(_scintilla.as<::IVirtualSurfaceUpdatesCallbackNative>().get()));
		}
		catch (...)
		{
			_wrapper->RetireSurface();
			_vsisNative = nullptr;
			throw;
		}

		// The SurfaceImageSource object's underlying
		// ISurfaceImageSourceNativeWithD2D object will contain the completed bitmap.

		const auto horizontalScrollBar{ GetTemplateChild(L"HorizontalScrollBar").try_as<ScrollBar>() };
		const auto verticalScrollBar{ GetTemplateChild(L"VerticalScrollBar").try_as<ScrollBar>() };
		if (horizontalScrollBar)
		{
			_horizontalScrollBarScrollRevoker = horizontalScrollBar.Scroll(auto_revoke, { get_weak(), &EditorBaseControl::HorizontalScrollBar_Scroll });
		}
		if (verticalScrollBar)
		{
			_verticalScrollBarScrollRevoker = verticalScrollBar.Scroll(auto_revoke, { get_weak(), &EditorBaseControl::VerticalScrollBar_Scroll });
		}
		_wrapper->SetScrollBars(horizontalScrollBar, verticalScrollBar);

		if (const auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<Border>() })
		{
			_imageTargetSizeChangedRevoker = imageTarget.SizeChanged(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_SizeChanged });
			_imageTargetPointerMovedRevoker = imageTarget.PointerMoved(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_PointerMoved });
			_imageTargetPointerCaptureLostRevoker = imageTarget.PointerCaptureLost(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_PointerCaptureLost });
			_imageTargetPointerEnteredRevoker = imageTarget.PointerEntered(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_PointerEntered });
			_imageTargetPointerExitedRevoker = imageTarget.PointerExited(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_PointerExited });
			_imageTargetPointerWheelChangedRevoker = imageTarget.PointerWheelChanged(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_PointerWheelChanged });
			_imageTargetDragEnterRevoker = imageTarget.DragEnter(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_DragEnter });
			_imageTargetDragOverRevoker = imageTarget.DragOver(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_DragOver });
			_imageTargetDragLeaveRevoker = imageTarget.DragLeave(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_DragLeave });
			_imageTargetDropRevoker = imageTarget.Drop(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_Drop });

			_wrapper->SetMouseCaptureElement(imageTarget);
			_imageTargetDragStartingRevoker = imageTarget.DragStarting(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_DragStarting });

			_imageTargetContextRequestedRevoker = imageTarget.ContextRequested(auto_revoke, { get_weak(), &EditorBaseControl::ImageTarget_ContextRequested });

			const ImageBrush brush{};
			brush.ImageSource(virtualSurfaceImageSource);
			imageTarget.Background(brush);
		}

		const auto root = _hasXamlRoot ? XamlRoot() : nullptr;
		UpdateDpi(static_cast<float>(root ? root.RasterizationScale() :
			_displayInformation ? _displayInformation.RawPixelsPerViewPixel() : 1.0));
		if (const auto target{ GetTemplateChild(L"ImageTarget").try_as<FrameworkElement>() })
		{
			UpdateSurfaceSize({ static_cast<float>(target.ActualWidth()), static_cast<float>(target.ActualHeight()) });
		}

		// Todo: Evaluate if this is an appropriate place to add this event (and other code in this method)
		_suspendingRevoker = Application::Current().Suspending(auto_revoke, { get_weak(), &EditorBaseControl::Application_Suspending });
	}

	// Todo: Focus bug: deactive window, click on control, press ctrl+a quickly. result: selection disappears

	void EditorBaseControl::OnGotFocus(RoutedEventArgs const &e)
	{
		__super::OnGotFocus(e);
		if (IsFinalized()) return;

		_isFocused = true;

		_scintilla->FocusChanged(true);
	}

	void EditorBaseControl::OnLostFocus(RoutedEventArgs const &e)
	{
		__super::OnLostFocus(e);
		if (IsFinalized()) return;

		_isFocused = false;

		struct ReleaseInactivePopup {
			std::shared_ptr<::WinUIEditor::MainWrapper> wrapper;
			winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> scintilla;
			~ReleaseInactivePopup() noexcept {
				if (!scintilla->IsAutoCompleteActive()) wrapper->ReleaseAutocompletePopup();
			}
		} cleanup{ _wrapper, _scintilla };
		_scintilla->FocusChanged(false);
	}

	void EditorBaseControl::OnPointerPressed(DUX::Input::PointerRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		__super::OnPointerPressed(e);

		Focus(FocusState::Pointer);

		// The focus state seems to get confused if the following code is placed in ImageTarget_PointerPressed.
		// OnPointerReleased is the same for symmetry. ImageTarget_PointerMoved is there to show correct cursor
		// when moving the cursor over the scrollbar (UWP).

		if (auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<UIElement>() }) // Todo: Store this
		{
			auto point{ e.GetCurrentPoint(imageTarget) };
			auto scaled{ point.Position() };
			switch (point.Properties().PointerUpdateKind())
			{
			case DUI::PointerUpdateKind::LeftButtonPressed:
				_scintilla->PointerPressed(Point{ scaled.X * _dpiScale, scaled.Y * _dpiScale }, point.Timestamp() / 1000ul, e.KeyModifiers());
				break;
			case DUI::PointerUpdateKind::RightButtonPressed:
				_scintilla->RightPointerPressed(Point{ scaled.X * _dpiScale, scaled.Y * _dpiScale }, point.Timestamp() / 1000ul, e.KeyModifiers());
				break;
			}
			// Todo: make sure the loss of precision is not going to realistically cause a problem
		}
	}

	void EditorBaseControl::OnPointerReleased(DUX::Input::PointerRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		__super::OnPointerReleased(e);

		if (auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<UIElement>() }) // Todo: Store this
		{
			auto point{ e.GetCurrentPoint(imageTarget) };
			auto scaled{ point.Position() };
			switch (point.Properties().PointerUpdateKind())
			{
			case DUI::PointerUpdateKind::LeftButtonReleased:
				_scintilla->PointerReleased(Point{ scaled.X * _dpiScale, scaled.Y * _dpiScale }, point.Timestamp() / 1000ul, e.KeyModifiers());
				break;
			}
		}

		e.Handled(true); // Prevents control from losing focus on pointer released
		// See https://stackoverflow.com/questions/59392044/uwp-control-to-keep-focus-after-mouse-click
		// Alternate approach: call Focus in OnFocusLost
	}

	AutomationPeer EditorBaseControl::OnCreateAutomationPeer()
	{
		return make<EditorBaseControlAutomationPeer>(*this);
	}

	void EditorBaseControl::ImageTarget_PointerMoved(IInspectable const &/*sender*/, PointerRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		if (auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<UIElement>() }) // Todo: Store this
		{
			auto point{ e.GetCurrentPoint(imageTarget) };
			auto scaled{ point.Position() };
			auto x{ scaled.X * _dpiScale };
			auto y{ scaled.Y * _dpiScale };

			_scintilla->PointerMoved(Point{ x, y }, point.Timestamp() / 1000ul, e.KeyModifiers(), point);
		}
	}

	void EditorBaseControl::ImageTarget_PointerCaptureLost(IInspectable const &/*sender*/, PointerRoutedEventArgs const &/*e*/)
	{
		if (IsFinalized()) return;
		if (!_isPointerOver)
		{
			// Todo: if you, e.g. hover over a HyperlinkButton when this is called, you will get an arrow instead of the hand you want
			winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().PointerCursor(Windows::UI::Core::CoreCursor{ Windows::UI::Core::CoreCursorType::Arrow, 0 });
		}
	}

	void EditorBaseControl::ImageTarget_PointerEntered(IInspectable const &/*sender*/, PointerRoutedEventArgs const &/*e*/)
	{
		if (IsFinalized()) return;
		_isPointerOver = true;
	}

	void EditorBaseControl::ImageTarget_PointerExited(IInspectable const &/*sender*/, PointerRoutedEventArgs const &/*e*/)
	{
		if (IsFinalized()) return;
		_isPointerOver = false;
		if (!_wrapper->HaveMouseCapture())
		{
			winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().PointerCursor(Windows::UI::Core::CoreCursor{ Windows::UI::Core::CoreCursorType::Arrow, 0 });
		}
		_scintilla->PointerExited();
	}

	void EditorBaseControl::OnKeyDown(KeyRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		__super::OnKeyDown(e);

		const auto modifiers{ GetKeyModifiersForCurrentThread() };

		auto handled = true;
		_scintilla->KeyDown(e.Key(), modifiers, e.KeyStatus().IsExtendedKey, &handled); // Todo: Or use VirtualKey?

		if (!handled
			&& e.Key() == VirtualKey::F10 && (modifiers & VirtualKeyModifiers::Shift) == VirtualKeyModifiers::Shift
			&& ShowContextMenuAtCurrentPosition())
		{
			handled = true;
		}

		e.Handled(handled);
	}

	void EditorBaseControl::OnKeyUp(KeyRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		if (e.Key() == VirtualKey::Application)
		{
			e.Handled(ShowContextMenuAtCurrentPosition());
		}
	}

	void EditorBaseControl::EditorBaseControl_CharacterReceived(DUX::UIElement const &/*sender*/, CharacterReceivedRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		if (_isFocused)
		{
			_scintilla->CharacterReceived(e.Character());
			e.Handled(true);
		}
	}

	void EditorBaseControl::ImageTarget_SizeChanged(IInspectable const &/*sender*/, SizeChangedEventArgs const &args)
	{
		UpdateSurfaceSize(args.NewSize());
	}

	void EditorBaseControl::UpdateSurfaceSize(Size size)
	{
		if (IsFinalized() || !_vsisNative) return;
		int width, height;
		if (!TryConvertDipSizeToPixels(size, _dpiScale, width, height)) return;
		_viewportGeometryDirty = true;
		const auto oldWidth = _wrapper->Width(), oldHeight = _wrapper->Height();
		if (width != oldWidth || height != oldHeight)
		{
			check_hresult(_vsisNative->Resize(width, height));
			// The old viewport is still available until the wrapper is updated.
			if (width != oldWidth) _scintilla->BeforeWidthChange();
			_wrapper->Width(width);
			_wrapper->Height(height);
			_scintilla->SizeChanged(oldWidth, oldHeight);
		}
	}

	Rect EditorBaseControl::GutterBounds()
	{
		if (IsFinalized() || !IsLoadedCompat() || !std::isfinite(_dpiScale) || _dpiScale <= 0) return {};
		const auto imageTarget{ GetTemplateChild(L"ImageTarget").try_as<FrameworkElement>() };
		if (!imageTarget) return {};
		const auto bounds = _scintilla->GutterRectangle();
		const Rect dips{ static_cast<float>(bounds.left / _dpiScale), static_cast<float>(bounds.top / _dpiScale),
			static_cast<float>(bounds.Width() / _dpiScale), static_cast<float>(bounds.Height() / _dpiScale) };
		try { return imageTarget.TransformToVisual(*this).TransformBounds(dips); }
		catch (winrt::hresult_error const &) { return {}; }
	}

	bool EditorBaseControl::AutomationPointFromRoot(Point &point) const
	{
		if (!IsDrawingVisible() || !std::isfinite(_dpiScale) || _dpiScale <= 0 ||
			!std::isfinite(point.X) || !std::isfinite(point.Y)) return false;
		// The XAML UIA adapter has already converted screen to root physical pixels.
		float x = point.X / _dpiScale;
		float y = point.Y / _dpiScale;
		if (!_wrapper->TransformFromRoot(x, y)) return false;
		point = { x * _dpiScale, y * _dpiScale };
		return std::isfinite(point.X) && std::isfinite(point.Y);
	}

	void EditorBaseControl::ImageTarget_PointerWheelChanged(IInspectable const &sender, PointerRoutedEventArgs const &e)
	{
		if (IsFinalized()) return;
		if (e.Handled())
			return;
		auto properties{ e.GetCurrentPoint(sender.as<UIElement>()).Properties() };
		const auto modifiers{ e.KeyModifiers() };
		if (!_mouseWheelZoomEnabled && !properties.IsHorizontalMouseWheel() &&
			(static_cast<uint32_t>(modifiers) & static_cast<uint32_t>(VirtualKeyModifiers::Control)) &&
			!(static_cast<uint32_t>(modifiers) & static_cast<uint32_t>(VirtualKeyModifiers::Shift)))
		{
			// Leave the event unhandled so the host can apply its own zoom policy.
			return;
		}
		_scintilla->PointerWheelChanged(properties.MouseWheelDelta(), properties.IsHorizontalMouseWheel(), e.KeyModifiers());
	}

	void EditorBaseControl::ImageTarget_DragEnter(IInspectable const &/*sender*/, DragEventArgs const &e)
	{
		if (IsFinalized()) return;
		DataPackageOperation op;
		_scintilla->DragEnter(e.DataView(), e.AllowedOperations(), e.Modifiers(), op);
		e.AcceptedOperation(op);
		e.DragUIOverride().IsContentVisible(false);
		e.DragUIOverride().IsCaptionVisible(false);
	}

	void EditorBaseControl::ImageTarget_DragOver(IInspectable const &sender, DragEventArgs const &e)
	{
		if (IsFinalized()) return;
		auto point{ e.GetPosition(sender.as<UIElement>()) };
		point.X *= _dpiScale;
		point.Y *= _dpiScale;
		DataPackageOperation op;
		_scintilla->DragOver(point, e.AllowedOperations(), e.Modifiers(), op);
		e.AcceptedOperation(op);
	}

	void EditorBaseControl::ImageTarget_DragLeave(IInspectable const &/*sender*/, DragEventArgs const &/*e*/)
	{
		if (IsFinalized()) return;
		_scintilla->DragLeave();
	}

	winrt::fire_and_forget EditorBaseControl::ImageTarget_Drop(IInspectable sender, DragEventArgs e)
	{
		auto lifetime = get_strong();
		if (IsFinalized()) co_return;
		// Leave file drops available to the host's file-opening handler.
		if (e.DataView().Contains(StandardDataFormats::StorageItems()) ||
			!e.DataView().Contains(StandardDataFormats::Text())) co_return;
		e.Handled(true);
		e.AcceptedOperation(DataPackageOperation::None);
		auto deferral = e.GetDeferral();
		try
		{
			auto point = e.GetPosition(sender.as<UIElement>());
			point.X *= _dpiScale;
			point.Y *= _dpiScale;
			const auto operation = co_await _scintilla->DropAsync(point, e.DataView(), e.AllowedOperations(), e.Modifiers());
			e.AcceptedOperation(operation);
		}
		catch (winrt::hresult_error const &)
		{
			e.AcceptedOperation(DataPackageOperation::None);
		}
		deferral.Complete();
	}

	void EditorBaseControl::ImageTarget_DragStarting(UIElement const &/*sender*/, DragStartingEventArgs const &e)
	{
		if (IsFinalized()) return;
		e.AllowedOperations(DataPackageOperation::Copy | DataPackageOperation::Move);
		e.Data().SetText(_scintilla->GetDragData());
		e.DragUI().SetContentFromDataPackage();
	}

	void EditorBaseControl::ImageTarget_ContextRequested(UIElement const &sender, ContextRequestedEventArgs const &e)
	{
		if (IsFinalized()) return;
		Point point;
		if (e.TryGetPosition(sender, point))
		{
			e.Handled(ShowContextMenu(sender, point));
		}
		else if (const auto frameworkElement{ sender.try_as<FrameworkElement>() })
		{
			e.Handled(ShowContextMenuAtCurrentPosition());
		}
	}

	void EditorBaseControl::ContextMenuItem_Click(Windows::Foundation::IInspectable const &sender, DUX::RoutedEventArgs const &/*e*/)
	{
		if (IsFinalized()) return;
		_scintilla->WndProc(static_cast<Scintilla::Message>(unbox_value<ScintillaMessage>(sender.as<FrameworkElement>().Tag())), 0, 0);
	}

	void EditorBaseControl::HorizontalScrollBar_Scroll(IInspectable const &/*sender*/, ScrollEventArgs const &e)
	{
		if (IsFinalized()) return;
		_scintilla->HorizontalScroll(static_cast<Scintilla::Internal::ScrollEventType>(e.ScrollEventType()), static_cast<int>(e.NewValue()));
	}

	void EditorBaseControl::VerticalScrollBar_Scroll(IInspectable const &/*sender*/, ScrollEventArgs const &e)
	{
		if (IsFinalized()) return;
		_scintilla->Scroll(static_cast<Scintilla::Internal::ScrollEventType>(e.ScrollEventType()), e.NewValue());
	}

	LRESULT EditorBaseControl::WndProc(IInspectable const &tag, UINT msg, WPARAM /*wParam*/, LPARAM lParam)
	{
		if (msg == WM_NOTIFY)
		{
			const auto data{ reinterpret_cast<Scintilla::NotificationData *>(lParam) };
			const auto sender{ tag.as<EditorBaseControl>() };
			sender->InternalNotifyMessageReceived(*sender, lParam); // Internal subscribers receive notifications before public subscriptions
			sender->_notifyMessageReceived(*sender, lParam);
			const auto editor = sender->_editorWrapper.as<implementation::Editor>();
			// The host only needs scalar metadata, including during large history
			// replays. ProcessEvent still delivers the full borrowed-text event
			// to any Editor.Modified listeners after the host observes each step.
			if (data->nmhdr.code == Scintilla::Notification::Modified && sender->_modificationSummary)
				sender->_modificationSummary(static_cast<int32_t>(data->modificationType), static_cast<int32_t>(data->position),
					static_cast<int32_t>(data->length), static_cast<int32_t>(data->linesAdded), static_cast<int32_t>(data->token));
			editor->ProcessEvent(data);
		}

		return 0;
	}

	event_token EditorBaseControl::DpiChanged(EventHandler<double> const &handler)
	{
		return _dpiChangedEvent.add(handler);
	}

	void EditorBaseControl::DpiChanged(event_token const &token) noexcept
	{
		_dpiChangedEvent.remove(token);
	}

	event_token EditorBaseControl::ModificationSummary(WinUIEditor::ModificationSummaryHandler const &handler)
	{
		return _modificationSummary.add(handler);
	}

	void EditorBaseControl::ModificationSummary(event_token const &token) noexcept
	{
		_modificationSummary.remove(token);
	}

	event_token EditorBaseControl::NotifyMessageReceived(EventHandler<int64_t> const &handler)
	{
		return _notifyMessageReceived.add(handler);
	}

	void EditorBaseControl::NotifyMessageReceived(event_token const &token) noexcept
	{
		_notifyMessageReceived.remove(token);
	}

	float EditorBaseControl::DpiScale()
	{
		return _dpiScale;
	}

	void EditorBaseControl::Application_Suspending(IInspectable const &/*sender*/, SuspendingEventArgs const &/*args*/)
	{
		if (IsFinalized()) return;
		// Required or crashes on resume
		// https://learn.microsoft.com/en-us/windows/uwp/gaming/directx-and-xaml-interop
		// https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_3/nf-dxgi1_3-idxgidevice3-trim
		// Todo: Should ClearResources get called too? https://github.com/microsoft/Win2D/blob/master/winrt/lib/drawing/CanvasDevice.cpp#L1040
		_wrapper->TrimDxgiDevice();
	}
}
