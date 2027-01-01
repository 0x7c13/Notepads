// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include "pch.h"
#include "NativeJournal.h"
#include <fileapifromapp.h>
#pragma comment(lib, "bcrypt.lib")

namespace WinUIEditor
{
	namespace
	{
		constexpr size_t HeaderLength = 48;
		constexpr size_t FrameLength = 56;
		constexpr std::string_view HeaderMagic = "NPJRNL02";
		constexpr uint32_t FormatVersion = 2;
		constexpr uint32_t FrameMagic = 0x3246524e; // "NRF2"
		constexpr size_t ChunkLength = 65536;
		constexpr size_t QueueLimit = 4 * 1024 * 1024;
		void CheckNt(NTSTATUS status)
		{
			if (status < 0)
				winrt::throw_hresult(HRESULT_FROM_NT(status));
		}
		void Put(std::vector<uint8_t> &bytes, size_t offset, uint64_t value, size_t width)
		{
			for (size_t i = 0; i < width; ++i)
				bytes[offset + i] = static_cast<uint8_t>(value >> (8 * i));
		}
		uint64_t Get(const uint8_t *bytes, size_t offset, size_t width)
		{
			uint64_t result = 0;
			for (size_t i = 0; i < width; ++i)
				result |= uint64_t{bytes[offset + i]} << (8 * i);
			return result;
		}
		// Little-endian layouts as offset:width.
		// Header: 0:8 magic, 8:4 version, 12:4 header length, 16:8 base sequence,
		// 24:8 document length, 32:8 zero, 40:4 former CRC32, 44:4 zero.
		// Frame: 0:4 magic, 4:4 kind, 8:8 sequence, 16:4 payload length, 20:4 zero,
		// 24:8 position, 32:8 length, 40:8 document length, 48:4 former CRC32,
		// 52:4 zero, then the payload.
		// The former CRC32 fields are written as zero and ignored on read. The
		// mandatory prefix SHA-256 and the structural checks in Inspect are the
		// integrity boundary.
		std::vector<uint8_t> Header(uint64_t sequence, uint64_t length)
		{
			std::vector<uint8_t> bytes(HeaderLength);
			memcpy(bytes.data(), HeaderMagic.data(), HeaderMagic.size());
			Put(bytes, 8, FormatVersion, 4);
			Put(bytes, 12, HeaderLength, 4);
			Put(bytes, 16, sequence, 8);
			Put(bytes, 24, length, 8);
			return bytes;
		}
		void AppendFrame(std::vector<uint8_t> &bytes,
			JournalFrameKind kind, uint64_t sequence, uint64_t position, uint64_t length, uint64_t documentLength, std::string_view text)
		{
			if (text.size() > ChunkLength)
				winrt::throw_hresult(E_INVALIDARG);
			const auto start = bytes.size();
			bytes.resize(start + FrameLength + text.size());
			Put(bytes, start, FrameMagic, 4);
			Put(bytes, start + 4, static_cast<uint32_t>(kind), 4);
			Put(bytes, start + 8, sequence, 8);
			Put(bytes, start + 16, text.size(), 4);
			Put(bytes, start + 24, position, 8);
			Put(bytes, start + 32, length, 8);
			Put(bytes, start + 40, documentLength, 8);
			if (!text.empty())
				memcpy(bytes.data() + start + FrameLength, text.data(), text.size());
		}
		void WriteAll(HANDLE file, std::vector<uint8_t> const &bytes)
		{
			size_t offset = 0;
			while (offset < bytes.size())
			{
				DWORD written;
				if (!WriteFile(file, bytes.data() + offset, static_cast<DWORD>(bytes.size() - offset), &written, nullptr))
					winrt::throw_last_error();
				if (!written)
					winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_WRITE_FAULT));
				offset += written;
			}
		}
		std::string Hex(std::array<uint8_t, 32> const &digest)
		{
			constexpr char digits[] = "0123456789abcdef";
			std::string result(64, '0');
			for (size_t i = 0; i < digest.size(); ++i)
			{
				result[2 * i] = digits[digest[i] >> 4];
				result[2 * i + 1] = digits[digest[i] & 15];
			}
			return result;
		}
		struct FileHandle
		{
			HANDLE value{INVALID_HANDLE_VALUE};
			explicit FileHandle(std::wstring const &path)
			{
				value = CreateFile2FromAppW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING, nullptr);
				if (value == INVALID_HANDLE_VALUE)
					winrt::throw_last_error();
			}
			~FileHandle()
			{
				if (value != INVALID_HANDLE_VALUE)
					CloseHandle(value);
			}
			FileHandle(FileHandle const &) = delete;
		};
		struct Hasher
		{
			BCRYPT_ALG_HANDLE algorithm{};
			BCRYPT_HASH_HANDLE hash{};
			std::vector<uint8_t> object;
			Hasher()
			{
				try
				{
					CheckNt(BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0));
					DWORD length, returned;
					CheckNt(BCryptGetProperty(
						algorithm, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&length), sizeof(length), &returned, 0));
					object.resize(length);
					CheckNt(BCryptCreateHash(algorithm, &hash, object.data(), length, nullptr, 0, 0));
				}
				catch (...)
				{
					if (hash)
						BCryptDestroyHash(hash);
					if (algorithm)
						BCryptCloseAlgorithmProvider(algorithm, 0);
					throw;
				}
			}
			~Hasher()
			{
				if (hash)
					BCryptDestroyHash(hash);
				if (algorithm)
					BCryptCloseAlgorithmProvider(algorithm, 0);
			}
			void Add(std::vector<uint8_t> const &bytes)
			{
				if (!bytes.empty())
					CheckNt(BCryptHashData(hash, const_cast<PUCHAR>(bytes.data()), static_cast<ULONG>(bytes.size()), 0));
			}
			std::string Finish()
			{
				std::array<uint8_t, 32> result{};
				CheckNt(BCryptFinishHash(hash, result.data(), static_cast<ULONG>(result.size()), 0));
				return Hex(result);
			}
		};
		[[noreturn]] void Corrupt()
		{
			winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_FILE_CORRUPT));
		}
		std::vector<uint8_t> ReadAll(HANDLE file, size_t length)
		{
			std::vector<uint8_t> bytes(length);
			size_t offset = 0;
			while (offset < length)
			{
				DWORD count;
				if (!ReadFile(file, bytes.data() + offset, static_cast<DWORD>(length - offset), &count, nullptr))
					winrt::throw_last_error();
				if (!count)
					Corrupt();
				offset += count;
			}
			return bytes;
		}
		using ReplayFrame = std::function<void(JournalFrameKind, uint64_t, uint64_t, std::vector<uint8_t> const &)>;
		JournalPrefix Inspect(JournalPrefix prefix, ReplayFrame const &apply = {}, std::function<bool()> const &canceled = {},
			std::optional<uint64_t> initialLength = {})
		{
			if (prefix.byteLength < HeaderLength || prefix.sha256.size() != 64 || prefix.sequence < prefix.baseSequence)
				Corrupt();
			FileHandle file(prefix.path);
			Hasher hash;
			auto header = ReadAll(file.value, HeaderLength);
			if (memcmp(header.data(), HeaderMagic.data(), HeaderMagic.size()) || Get(header.data(), 8, 4) != FormatVersion ||
				Get(header.data(), 12, 4) != HeaderLength ||
				Get(header.data(), 16, 8) != prefix.baseSequence || Get(header.data(), 24, 8) > INT32_MAX || Get(header.data(), 32, 8) ||
				Get(header.data(), 44, 4))
				Corrupt();
			hash.Add(header);
			uint64_t length = Get(header.data(), 24, 8), beforeLength = length, sequence = prefix.baseSequence, consumed = HeaderLength;
			uint64_t maximumLength = length;
			if (initialLength && *initialLength != length)
				Corrupt();
			bool operation = false;
			while (consumed < prefix.byteLength)
			{
				if (canceled && canceled())
					throw winrt::hresult_canceled();
				if (prefix.byteLength - consumed < FrameLength)
					Corrupt();
				auto frame = ReadAll(file.value, FrameLength);
				const auto kind = static_cast<JournalFrameKind>(Get(frame.data(), 4, 4));
				const auto frameSequence = Get(frame.data(), 8, 8), count = Get(frame.data(), 16, 4);
				const auto position = Get(frame.data(), 24, 8), amount = Get(frame.data(), 32, 8), postLength = Get(frame.data(), 40, 8);
				if (Get(frame.data(), 0, 4) != FrameMagic || count > ChunkLength || count > prefix.byteLength - consumed - FrameLength ||
					Get(frame.data(), 20, 4) || Get(frame.data(), 52, 4))
					Corrupt();
				auto payload = ReadAll(file.value, static_cast<size_t>(count));
				hash.Add(frame);
				hash.Add(payload);
				if (kind == JournalFrameKind::Abort)
				{
					if (!operation || frameSequence != sequence || count || position || amount || postLength != beforeLength)
						Corrupt();
					length = beforeLength;
					operation = false;
				}
				else
				{
					if (sequence == UINT64_MAX || frameSequence != sequence + 1)
						Corrupt();
					switch (kind)
					{
					case JournalFrameKind::Begin:
						if (operation || count || position || amount || postLength)
							Corrupt();
						operation = true;
						beforeLength = length;
						break;
					case JournalFrameKind::Insert:
						if (!operation || !count || amount != count || position > length || postLength || count > INT32_MAX - length)
							Corrupt();
						length += count;
						maximumLength = std::max(maximumLength, length);
						break;
					case JournalFrameKind::Delete:
						if (!operation || count || !amount || position > length || amount > length - position || postLength)
							Corrupt();
						length -= amount;
						break;
					case JournalFrameKind::Commit:
						if (!operation || count || position || amount || postLength != length)
							Corrupt();
						operation = false;
						++sequence;
						break;
					default:
						Corrupt();
					}
				}
				if (apply)
					apply(kind, position, amount, payload);
				consumed += FrameLength + count;
			}
			if (operation || sequence != prefix.sequence)
				Corrupt();
			if (hash.Finish() != prefix.sha256)
				Corrupt();
			prefix.documentByteLength = length;
			prefix.maximumDocumentByteLength = maximumLength;
			return prefix;
		}
		void ValidateCanonical(Scintilla::Internal::Document const &document, std::function<bool()> const &canceled = {})
		{
			std::vector<char> bytes(ChunkLength);
			unsigned int remaining = 0;
			uint8_t minimum = 0x80, maximum = 0xbf;
			for (Sci::Position offset = 0; offset < document.Length();)
			{
				if (canceled && canceled())
					throw winrt::hresult_canceled();
				const auto count = std::min(static_cast<Sci::Position>(ChunkLength), document.Length() - offset);
				document.GetCharRange(bytes.data(), offset, count);
				for (Sci::Position i = 0; i < count; ++i)
				{
					const auto value = static_cast<uint8_t>(bytes[i]);
					if (remaining)
					{
						if (value < minimum || value > maximum)
							Corrupt();
						--remaining;
						minimum = 0x80;
						maximum = 0xbf;
					}
					else if (value < 0x80)
					{
						if (value == '\n')
							Corrupt();
					}
					else if (value >= 0xc2 && value <= 0xdf)
						remaining = 1;
					else if (value >= 0xe0 && value <= 0xef)
					{
						remaining = 2;
						minimum = value == 0xe0 ? 0xa0 : 0x80;
						maximum = value == 0xed ? 0x9f : 0xbf;
					}
					else if (value >= 0xf0 && value <= 0xf4)
					{
						remaining = 3;
						minimum = value == 0xf0 ? 0x90 : 0x80;
						maximum = value == 0xf4 ? 0x8f : 0xbf;
					}
					else
						Corrupt();
				}
				offset += count;
			}
			if (remaining)
				Corrupt();
		}
	} // namespace

	NativeJournalFile::NativeJournalFile(std::wstring path, uint64_t sequence, uint64_t length)
		: _path(std::move(path)), _baseSequence(sequence), _writtenSequence(sequence), _writtenDocumentLength(length)
	{
		_file = CreateFile2FromAppW(_path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, OPEN_EXISTING, nullptr);
		if (_file == INVALID_HANDLE_VALUE)
			winrt::throw_last_error();
		try
		{
			LARGE_INTEGER size;
			if (!GetFileSizeEx(_file, &size))
				winrt::throw_last_error();
			if (size.QuadPart != 0)
				winrt::throw_hresult(E_INVALIDARG);
			InitializeHash();
		}
		catch (...)
		{
			if (_hash)
				BCryptDestroyHash(_hash);
			if (_algorithm)
				BCryptCloseAlgorithmProvider(_algorithm, 0);
			CloseHandle(_file);
			throw;
		}
	}

	NativeJournalFile::~NativeJournalFile() noexcept
	{
		if (_hash)
			BCryptDestroyHash(_hash);
		if (_algorithm)
			BCryptCloseAlgorithmProvider(_algorithm, 0);
		if (_file != INVALID_HANDLE_VALUE)
			CloseHandle(_file);
	}

	void NativeJournalFile::InitializeHash()
	{
		CheckNt(BCryptOpenAlgorithmProvider(&_algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0));
		DWORD size, returned;
		CheckNt(BCryptGetProperty(_algorithm, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&size), sizeof(size), &returned, 0));
		_hashObject.resize(size);
		CheckNt(BCryptCreateHash(_algorithm, &_hash, _hashObject.data(), size, nullptr, 0, 0));
	}

	std::string NativeJournalFile::CurrentHash()
	{
		std::vector<uint8_t> copyObject(_hashObject.size());
		BCRYPT_HASH_HANDLE copy{};
		CheckNt(BCryptDuplicateHash(_hash, &copy, copyObject.data(), static_cast<ULONG>(copyObject.size()), 0));
		std::array<uint8_t, 32> digest{};
		const auto result = BCryptFinishHash(copy, digest.data(), static_cast<ULONG>(digest.size()), 0);
		BCryptDestroyHash(copy);
		CheckNt(result);
		return Hex(digest);
	}

	std::shared_ptr<NativeJournalFile> NativeJournalFile::Start(std::wstring path, uint64_t sequence, uint64_t length)
	{
		auto file = std::shared_ptr<NativeJournalFile>(new NativeJournalFile(std::move(path), sequence, length));
		file->Queue({Header(sequence, length), sequence, length, true});
		std::thread([file]() { file->Run(); }).detach();
		return file;
	}

	void NativeJournalFile::Queue(Work work, std::function<void()> const &check)
	{
		std::unique_lock guard(_mutex);
		while (SUCCEEDED(_failure) && !_stopping && _queuedBytes + work.bytes.size() > QueueLimit)
		{
			if (check) check();
			_changed.wait_for(guard, std::chrono::milliseconds(20));
		}
		if (check) check();
		if (FAILED(_failure))
			winrt::throw_hresult(_failure);
		if (_stopping)
			winrt::throw_hresult(RO_E_CLOSED);
		const auto size = work.bytes.size();
		_queue.push_back(std::move(work));
		_logicalBytes += size;
		_queuedBytes += size;
		_changed.notify_all();
	}

	void NativeJournalFile::Append(
		JournalFrameKind kind, uint64_t sequence, uint64_t position, uint64_t length, uint64_t documentLength, std::string_view bytes)
	{
		std::vector<uint8_t> frame;
		AppendFrame(frame, kind, sequence, position, length, documentLength, bytes);
		Queue({std::move(frame), sequence, documentLength,
			kind == JournalFrameKind::Commit || kind == JournalFrameKind::Abort});
	}

	void NativeJournalFile::RecordFailure(HRESULT error) noexcept
	{
		std::lock_guard guard(_mutex);
		if (SUCCEEDED(_failure))
			_failure = error;
		_changed.notify_all();
	}
	// Batch only the interior of one operation. Begin and each Commit/Abort
	// keep separate queue entries and published prefixes keep their own hash.
	class NativeJournalFile::FrameBatch
	{
		NativeJournalFile &file;
		const uint64_t sequence;
		const std::function<void()> check;
		std::vector<uint8_t> pending;
		size_t historyStart{}, historyRemoved{}, historyInserted{};
		void Submit()
		{
			file.Queue({std::move(pending), sequence}, check);
			pending.clear();
		}
	  public:
		FrameBatch(NativeJournalFile &file_, uint64_t sequence_, const std::function<void()> &check_ = {}) :
			file(file_), sequence(sequence_), check(check_)
		{
			// Once Begin is queued the caller can abort even if the next
			// allocation fails or cancellation drops the remaining local frames.
			AppendFrame(pending, JournalFrameKind::Begin, sequence, 0, 0, 0, {});
			Submit();
		}
		void Append(JournalFrameKind kind, uint64_t position, uint64_t length, std::string_view bytes = {})
		{
			if (check) check();
			// A batch, including its last header, never exceeds the largest
			// existing single-frame write. Never split a frame across batches.
			if (pending.size() + bytes.size() > ChunkLength) Submit();
			AppendFrame(pending, kind, sequence, position, length, 0, bytes);
		}
		void AppendRange(Scintilla::Internal::SplitView text, size_t source, size_t start, uint64_t removed, size_t inserted)
		{
			// The replay position can differ from the live source after a disjoint edit.
			if (source > text.length || inserted > text.length - source)
				winrt::throw_hresult(E_UNEXPECTED);
			if (removed)
				Append(JournalFrameKind::Delete, start, removed);
			while (inserted)
			{
				const auto available = source < text.length1 ? text.length1 - source : inserted;
				const auto count = std::min({ChunkLength, available, inserted});
				const char *bytes = source < text.length1 ? text.segment1 + source : text.segment2 + source;
				Append(JournalFrameKind::Insert, start, count, {bytes, count});
				inserted -= count;
				source += count;
				start += count;
			}
		}
		// Keep one pending replacement in current document coordinates. Only
		// read its bytes when emitting frames, never retain a view across edits.
		void AddHistoryEdit(const Scintilla::Internal::Document &document, size_t position, size_t removed, size_t inserted)
		{
			if (historyRemoved || historyInserted)
			{
				const size_t end = historyStart + historyInserted;
				const size_t editEnd = position + removed;
				// A replacement already needs both frame types, so bridging a
				// short gap costs less than another header. Keep sparse edits sparse.
				const size_t gap = historyRemoved && historyInserted ? FrameLength - 1 : 0;
				if (position <= end + gap && historyStart <= editEnd + gap)
				{
					const size_t start = std::min(historyStart, position);
					const size_t covered = std::max(end, editEnd) - start;
					historyRemoved += covered - historyInserted;
					historyInserted = covered - removed + inserted;
					historyStart = start;
					return;
				}
				// This notification follows the edit. A disjoint edit to the
				// left shifted the source bytes, but not their replay position.
				const size_t source = position < historyStart ? historyStart - removed + inserted : historyStart;
				AppendRange(document.AllView(), source, historyStart, historyRemoved, historyInserted);
			}
			historyStart = position;
			historyRemoved = removed;
			historyInserted = inserted;
		}
		void FinishHistory(const Scintilla::Internal::Document &document)
		{
			AppendRange(document.AllView(), historyStart, historyStart, historyRemoved, historyInserted);
			Finish();
		}
		void Finish()
		{
			if (!pending.empty()) Submit();
		}
		void FinishPreparation()
		{
			// Only replacement preparation on the worker waits for disk I/O.
			Finish();
			file.WaitForQueueDrain(check);
		}
	};
	void NativeJournalFile::WaitForQueueDrain(std::function<void()> const &check)
	{
		std::unique_lock guard(_mutex);
		while (_queuedBytes && SUCCEEDED(_failure) && !_stopping)
		{
			check();
			_changed.wait_for(guard, std::chrono::milliseconds(20));
		}
		if (FAILED(_failure)) winrt::throw_hresult(_failure);
		if (_stopping) winrt::throw_hresult(RO_E_CLOSED);
		check();
	}

	void NativeJournalFile::Run() noexcept
	{
		try
		{
			for (;;)
			{
				Work work;
				{
					std::unique_lock guard(_mutex);
					_changed.wait(guard, [&]() { return !_queue.empty() || _stopping || FAILED(_failure); });
					if (FAILED(_failure))
						winrt::throw_hresult(_failure);
					if (_queue.empty() && _stopping)
						break;
					work = std::move(_queue.front());
					_queue.pop_front();
				}
				WriteAll(_file, work.bytes);
				{
					std::lock_guard guard(_mutex);
					CheckNt(BCryptHashData(_hash, work.bytes.data(), static_cast<ULONG>(work.bytes.size()), 0));
					_writtenBytes += work.bytes.size();
					_queuedBytes -= work.bytes.size();
					if (work.commit)
					{
						_writtenSequence = work.committedSequence;
						_writtenDocumentLength = work.committedDocumentLength;
						const auto requested = _requestedHashes.find(_writtenBytes);
						if (requested != _requestedHashes.end())
							if (auto digest = requested->second.lock())
								digest->value = CurrentHash();
					}
					_changed.notify_all();
				}
			}
			std::lock_guard flush(_flushMutex);
			if (!FlushFileBuffers(_file))
				winrt::throw_last_error();
			std::lock_guard guard(_mutex);
			_flushedBytes = _writtenBytes;
		}
		catch (...)
		{
			RecordFailure(winrt::to_hresult());
		}
		{
			std::lock_guard flush(_flushMutex);
			std::lock_guard guard(_mutex);
			if (_file != INVALID_HANDLE_VALUE)
			{
				CloseHandle(_file);
				_file = INVALID_HANDLE_VALUE;
			}
			_stopped = true;
			_changed.notify_all();
		}
	}

	JournalPrefix NativeJournalFile::Capture(uint64_t sequence, uint64_t documentLength)
	{
		std::lock_guard guard(_mutex);
		if (FAILED(_failure))
			winrt::throw_hresult(_failure);
		for (auto iterator = _requestedHashes.begin(); iterator != _requestedHashes.end();)
			if (iterator->second.expired())
				iterator = _requestedHashes.erase(iterator);
			else
				++iterator;
		auto digest = _requestedHashes[_logicalBytes].lock();
		if (!digest)
		{
			digest = std::make_shared<JournalDigest>();
			_requestedHashes[_logicalBytes] = digest;
		}
		if (_writtenSequence == sequence && _writtenBytes == _logicalBytes)
			digest->value = CurrentHash();
		return {_path, _baseSequence, sequence, _logicalBytes, documentLength, digest->value, digest};
	}

	JournalPrefix NativeJournalFile::Flush(JournalPrefix prefix)
	{
		std::unique_lock guard(_mutex);
		_changed.wait(guard, [&]() { return FAILED(_failure) || _writtenBytes >= prefix.byteLength || _stopped; });
		guard.unlock();
		std::lock_guard flush(_flushMutex);
		guard.lock();
		if (FAILED(_failure))
			winrt::throw_hresult(_failure);
		if (_writtenBytes < prefix.byteLength)
			winrt::throw_hresult(RO_E_CLOSED);
		// A successful flush covers every byte written through this handle
		// before it, so a prefix inside the flushed range is already durable.
		if (_file != INVALID_HANDLE_VALUE && _flushedBytes < prefix.byteLength)
		{
			// Writes may finish while the OS flushes. Only promise the prefix
			// known to be written before this call. Failure remains retryable.
			const auto through = _writtenBytes;
			guard.unlock();
			if (!FlushFileBuffers(_file))
				winrt::throw_last_error();
			guard.lock();
			if (FAILED(_failure))
				winrt::throw_hresult(_failure);
			_flushedBytes = through;
		}
		prefix.sha256 = prefix.digest ? prefix.digest->value : prefix.sha256;
		if (prefix.sha256.empty())
			winrt::throw_hresult(E_FAIL);
		return prefix;
	}

	void NativeJournalFile::Stop() noexcept
	{
		std::lock_guard guard(_mutex);
		_stopping = true;
		_changed.notify_all();
	}
	// Stopping proves only that the writer released its file. An earlier write failure
	// stays observable through Capture, Flush and Faulted, and must not fault shutdown.
	void NativeJournalFile::WaitStopped()
	{
		std::unique_lock guard(_mutex);
		_changed.wait(guard, [&]() { return _stopped; });
	}
	bool NativeJournalFile::IsStopped()
	{
		std::lock_guard guard(_mutex);
		return _stopped;
	}
	bool NativeJournalFile::Faulted()
	{
		std::lock_guard guard(_mutex);
		return FAILED(_failure);
	}

	JournalPrefix NativeJournalFile::Validate(std::wstring path, uint64_t baseSequence, uint64_t sequence, uint64_t byteLength,
		std::string const &sha256, std::function<bool()> const &canceled)
	{
		return Inspect({std::move(path), baseSequence, sequence, byteLength, 0, sha256, {}}, {}, canceled);
	}

	// The prefix comes from a live writer or from Validate. Matching its SHA-256
	// over the copied bytes proves they are that prefix, so no second Inspect.
	std::shared_ptr<NativeJournalFile> NativeJournalFile::Import(
		std::wstring path, JournalPrefix const &prefix, std::function<bool()> const &canceled)
	{
		if (canceled && canceled())
			throw winrt::hresult_canceled();
		auto file =
			std::shared_ptr<NativeJournalFile>(new NativeJournalFile(std::move(path), prefix.baseSequence, prefix.documentByteLength));
		FileHandle source(prefix.path);
		uint64_t copied = 0;
		while (copied < prefix.byteLength)
		{
			if (canceled && canceled())
				throw winrt::hresult_canceled();
			auto bytes = ReadAll(source.value, static_cast<size_t>(std::min(uint64_t{ChunkLength}, prefix.byteLength - copied)));
			WriteAll(file->_file, bytes);
			CheckNt(BCryptHashData(file->_hash, bytes.data(), static_cast<ULONG>(bytes.size()), 0));
			copied += bytes.size();
		}
		if (file->CurrentHash() != prefix.sha256)
			Corrupt();
		if (canceled && canceled())
			throw winrt::hresult_canceled();
		if (!FlushFileBuffers(file->_file))
			winrt::throw_last_error();
		file->_writtenBytes = file->_logicalBytes = file->_flushedBytes = copied;
		file->_writtenSequence = prefix.sequence;
		file->_writtenDocumentLength = prefix.documentByteLength;
		std::thread([file]() { file->Run(); }).detach();
		return file;
	}

	void NativeJournalFile::Replay(
		Scintilla::Internal::Document &document, JournalPrefix const &prefix, std::function<bool()> const &canceled)
	{
		document.SetUndoCollection(true);
		Inspect(
			prefix,
			[&](JournalFrameKind kind, uint64_t position, uint64_t amount, std::vector<uint8_t> const &bytes)
			{
				switch (kind)
				{
				case JournalFrameKind::Begin:
					document.BeginUndoAction();
					break;
				case JournalFrameKind::Insert:
					if (document.InsertString(static_cast<Sci::Position>(position), reinterpret_cast<const char *>(bytes.data()),
							static_cast<Sci::Position>(bytes.size())) != static_cast<Sci::Position>(bytes.size()))
						winrt::throw_hresult(E_OUTOFMEMORY);
					break;
				case JournalFrameKind::Delete:
					if (!document.DeleteChars(static_cast<Sci::Position>(position), static_cast<Sci::Position>(amount)))
						winrt::throw_hresult(E_FAIL);
					break;
				case JournalFrameKind::Commit:
					document.EndUndoAction();
					document.DeleteUndoHistory();
					break;
				case JournalFrameKind::Abort:
					document.EndUndoAction();
					document.Undo();
					document.DeleteUndoHistory();
					break;
				}
			},
			canceled, static_cast<uint64_t>(document.Length()));
		ValidateCanonical(document, canceled);
		document.SetSavePoint();
	}
	void NativeJournalFile::ValidateCanonicalDocument(Scintilla::Internal::Document const &document, std::function<bool()> const &canceled)
	{
		ValidateCanonical(document, canceled);
	}

	NativeDocumentJournal::NativeDocumentJournal(
		Scintilla::Internal::Document &document, std::shared_ptr<NativeJournalFile> file, uint64_t sequence)
		: _document(&document), _file(std::move(file)), _sequence(sequence)
	{
		document.AddWatcher(this, nullptr, true);
	}
	NativeDocumentJournal::~NativeDocumentJournal()
	{
		Detach();
	}
	void NativeDocumentJournal::Detach() noexcept
	{
		if (_document)
		{
			_document->RemoveWatcher(this, nullptr);
			_document = nullptr;
		}
		RequestStop();
	}
	void NativeDocumentJournal::RequestStop() noexcept
	{
		_stopRequested = true;
		if (!_preparingReplacement) _file->Stop();
	}
	void NativeDocumentJournal::BeginReplacement()
	{
		if (!_document || _operation || _preparingReplacement || _sequence == UINT64_MAX)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		_replacementPrefix = _file->Capture(_sequence, _document->Length());
		_preparingReplacement = _operation = true;
		_replacementStaged = false;
		_replacementSequence = _sequence + 1;
		_replacementOldLength = _document->Length();
	}
	void NativeDocumentJournal::StageInline(const Scintilla::Internal::InlineEdits &plan, std::function<void()> const &check)
	{
		_replacementNewLength = plan.finalLength;
		NativeJournalFile::FrameBatch batch(*_file, _replacementSequence, check);
		_replacementStaged = true;
		for (const auto &edit : plan.edits) {
			batch.Append(JournalFrameKind::Delete, edit.position, edit.removed.size());
			for (size_t offset = 0; offset < plan.replacement.size();) {
				const auto count = std::min(size_t{ChunkLength}, plan.replacement.size() - offset);
				batch.Append(JournalFrameKind::Insert, edit.position + offset, count, {plan.replacement.data() + offset, count});
				offset += count;
			}
		}
		batch.FinishPreparation();
	}
	void NativeDocumentJournal::StageReplacement(Scintilla::Internal::SplitView text, std::function<void()> const &check,
		const Scintilla::Internal::ReplacementBounds *bounds)
	{
		_replacementNewLength = text.length;
		NativeJournalFile::FrameBatch batch(*_file, _replacementSequence, check);
		_replacementStaged = true;
		auto stage = [&](size_t start, uint64_t removed, size_t end) {
			batch.AppendRange(text, start, start, removed, end - start);
		};
		if (bounds) {
			// Recovery stores only the new bytes. Coalesce nearby undo ranges
			// here when the gap costs less than the saved journal headers.
			for (size_t i = 0; i < bounds->spans.size();) {
				auto run = bounds->spans[i++];
				const auto bytes = [](const auto &range) {
					const size_t inserted = range.newEnd - range.newStart;
					const auto frames = (range.oldStart != range.oldEnd) + (inserted + ChunkLength - 1) / ChunkLength;
					return inserted + frames * FrameLength;
				};
				// A group of deletes can pay for an insert frame even if
				// the first two deletes alone cannot. Bound speculative work.
				size_t separate = bytes(run);
				size_t lastCheck = i;
				for (size_t j = i; j < bounds->spans.size() && j - i < FrameLength; ++j) {
					const auto &next = bounds->spans[j];
					if (next.oldStart - bounds->spans[j - 1].oldEnd >= 2 * FrameLength) break;
					separate += bytes(next);
					const Scintilla::Internal::ReplacementBounds::Span merged{
						run.oldStart, next.oldEnd, run.newStart, next.newEnd};
					if (bytes(merged) > separate) continue;
					run = merged;
					i = j + 1;
					separate = bytes(run);
					// Coalescing can advance over an exact 4096-frame boundary.
					if (i - lastCheck >= 4096) {
						check();
						lastCheck = i;
					}
				}
				stage(run.newStart, run.oldEnd - run.oldStart, run.newEnd);
			}
		} else {
			stage(0, _replacementOldLength, text.length);
		}
		batch.FinishPreparation();
	}
	void NativeDocumentJournal::AbortReplacementOnWorker() noexcept
	{
		if (!_replacementStaged) return;
		try { _file->Append(JournalFrameKind::Abort, _replacementSequence - 1, 0, 0, _replacementOldLength); }
		catch (...) { _file->RecordFailure(winrt::to_hresult()); }
	}
	void NativeDocumentJournal::CommitReplacement() noexcept
	{
		_sequence = _replacementSequence;
		try { _file->Append(JournalFrameKind::Commit, _sequence, 0, 0, _replacementNewLength); }
		catch (...) { _file->RecordFailure(winrt::to_hresult()); }
		FinishReplacement();
	}
	void NativeDocumentJournal::FinishReplacement() noexcept
	{
		_preparingReplacement = _operation = false;
		if (_stopRequested) _file->Stop();
	}
	void NativeDocumentJournal::AbandonReplacement() noexcept
	{
		// Exceptional scheduling failure must not leave an unterminated
		// operation followed by unrelated edits in an apparently healthy file.
		if (_replacementStaged) _file->RecordFailure(E_FAIL);
		FinishReplacement();
	}
	void NativeDocumentJournal::NotifyDeleted(Scintilla::Internal::Document *, void *) noexcept
	{
		_document = nullptr;
		_file->Stop();
	}
	JournalPrefix NativeDocumentJournal::Capture()
	{
		// Autosave may retain the last complete prefix during preparation;
		// staged frames never become a recovery checkpoint before Commit.
		if (_preparingReplacement && _document) return _replacementPrefix;
		if (!_document || _operation)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		return _file->Capture(_sequence, _document->Length());
	}
	void NativeDocumentJournal::CompleteEdit() noexcept
	{
		if (!_operation || !_document || _preparingReplacement)
			return;
		auto batch = std::move(_historyBatch);
		if (_sequence == UINT64_MAX)
		{
			_file->RecordFailure(HRESULT_FROM_WIN32(ERROR_ARITHMETIC_OVERFLOW));
			_operation = false;
			return;
		}
		++_sequence;
		try
		{
			if (batch) batch->FinishHistory(*_document);
			_file->Append(JournalFrameKind::Commit, _sequence, 0, 0, _document->Length());
		}
		catch (...)
		{
			_file->RecordFailure(winrt::to_hresult());
		}
		_operation = false;
	}
	void NativeDocumentJournal::NotifyGroupCompleted(Scintilla::Internal::Document *document, void *) noexcept
	{
		// A peer can end an empty undo group during a tentative deletion.
		// Only the outer publication can commit the observing journal.
		if (_preparingReplacement || document->ReplacementUndoStart() >= 0) return;
		CompleteEdit();
	}
	void NativeDocumentJournal::NotifyTransactionAborted(Scintilla::Internal::Document *, void *) noexcept
	{
		if (_preparingReplacement) return;
		if (!_operation)
			return;
		auto batch = std::move(_historyBatch);
		try
		{
			if (batch) batch->Finish();
			_file->Append(JournalFrameKind::Abort, _sequence, 0, 0, _document->Length());
		}
		catch (...)
		{
			_file->RecordFailure(winrt::to_hresult());
		}
		_operation = false;
	}
	void NativeDocumentJournal::NotifyModified(
		Scintilla::Internal::Document *document, Scintilla::Internal::DocModification modification, void *)
	{
		using namespace Scintilla;
		if (_preparingReplacement) return;
		if (!FlagSet(modification.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText))
		{
			// Container undo actions carry no text payload, but may be the
			// final step of a group that changed text earlier in the batch.
			if (FlagSet(modification.modificationType, ModificationFlags::Undo | ModificationFlags::Redo) &&
				FlagSet(modification.modificationType, ModificationFlags::LastStepInUndoRedo))
				CompleteEdit();
			return;
		}
		try
		{
			if (!_operation)
			{
				if (FlagSet(modification.modificationType, ModificationFlags::MultiStepUndoRedo))
					_historyBatch = std::make_unique<NativeJournalFile::FrameBatch>(*_file, _sequence + 1);
				else
					_file->Append(JournalFrameKind::Begin, _sequence + 1, 0, 0, 0);
				_operation = true;
			}
			const bool deleting = FlagSet(modification.modificationType, ModificationFlags::DeleteText);
			if (_historyBatch)
				_historyBatch->AddHistoryEdit(*document, modification.position,
					deleting ? modification.length : 0, deleting ? 0 : modification.length);
			else if (deleting)
				_file->Append(JournalFrameKind::Delete, _sequence + 1, modification.position, modification.length, 0);
			else
			{
				for (Sci::Position offset = 0; offset < modification.length;)
				{
					const auto count = std::min(static_cast<Sci::Position>(ChunkLength), modification.length - offset);
					_file->Append(JournalFrameKind::Insert, _sequence + 1, modification.position + offset, count, 0,
						{modification.text + offset, static_cast<size_t>(count)});
					offset += count;
				}
			}
		}
		catch (...)
		{
			// A failed append can leave the pending range in pre-edit coordinates.
			// Never retry it against the changed document in FinishHistory.
			_historyBatch.reset();
			_file->RecordFailure(winrt::to_hresult());
			_operation = true;
		}
		const bool undoRedo = FlagSet(modification.modificationType, ModificationFlags::Undo | ModificationFlags::Redo);
		if (undoRedo ? FlagSet(modification.modificationType, ModificationFlags::LastStepInUndoRedo)
					 : document->UndoSequenceDepth() == 0 && document->ReplacementUndoStart() < 0)
			CompleteEdit();
	}
} // namespace WinUIEditor
