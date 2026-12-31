#include "moa.hpp"
#include <condition_variable>
#include <exception>
#include <optional>
#include <unordered_map>

namespace moa {
namespace {
struct Storage {
    std::unique_ptr<byte[]> ptr;
    u32 capacity = 0;
    byte* grow(u32 size) {
        if (size > capacity) {
            ptr.reset(new byte[size]);
            capacity = size;
        }
        return ptr.get();
    }
};
struct Worker {
    Storage input, output;
    Handle event;
    Codec codec;
    const Entry* source = nullptr;
    std::optional<File> reader;
    const Block* verified = nullptr;
    const byte* data = nullptr;
};

// Dynamic assignment keeps the worker count and the number of outstanding
// buffers bounded. Only the ordered commit step waits for earlier blocks.
class Pool {
    Job& job;
    std::mutex mutex;
    std::condition_variable ready;
    std::exception_ptr failure;
    std::atomic<size_t> next{0};
    size_t committing = 0;

  public:
    explicit Pool(Job& job) : job(job) {}
    template <class Commit> void publish(size_t index, Commit commit) {
        std::unique_lock lock(mutex);
        ready.wait(lock, [&] { return failure || committing == index; });
        if (failure) throw Cancelled;
        job.check();
        commit();
        ++committing;
        lock.unlock();
        ready.notify_all();
    }

    template <class Work> void run(size_t count, u32 workers, Work work) {
        if (!count) return;
        auto task = [&] {
            try {
                Worker worker;
                for (;;) {
                    size_t i = next.fetch_add(1);
                    if (i >= count) return;
                    job.check();
                    work(i, worker);
                }
            } catch (...) {
                std::lock_guard lock(mutex);
                if (!failure) failure = std::current_exception();
                job.stopped = true;
                ready.notify_all();
            }
        };
        workers = std::min<u32>(workers, (u32)count);
        vector<std::thread> threads;
        threads.reserve(workers);
        for (u32 i = 1; i < workers; ++i) {
            try {
                threads.emplace_back(task);
            } catch (...) {
                break;
            } // use the threads that were started
        }
        task();
        for (auto& thread : threads) thread.join();
        if (failure) std::rethrow_exception(failure);
    }
};

u32 concurrency(u64 total, u32 largest, int strength) {
    const u32 cpu = std::clamp<u32>(GetActiveProcessorCount(ALL_PROCESSOR_GROUPS), 1, 16);
    if (total < 128 * KiB) return 1;
    u32 per = largest * 2 + (strength >= 16  ? (largest >= 2 * MiB ? 96 * MiB : 16 * MiB)
                             : strength >= 7 ? 8 * MiB
                                             : 2 * MiB);
    return std::min(cpu, std::max(1u, (256 * MiB) / per));
}

Format kind(const wstring& target) {
    wstring ext = suffix(target);
    if (ext == L".7z") return Format::Seven;
    if (ext == L".zip") return Format::Zip;
    if (ext == L".moa") return Format::Moa;
    throw Fallback;
}
struct Task {
    u32 index;
    u32 part;
    u64 start;
    u32 count;
    Method method;
};

// A flat histogram alone is insufficient. A repeating byte pattern can
// look uniform but still compress well, so check recurring words as well.
constexpr u32 sample = 16 * KiB;
bool random_sample(const byte* data) {
    u32 histogram[256]{};
    for (u32 i = 0; i < sample; ++i) ++histogram[data[i]];
    u32 score = 0;
    for (auto h : histogram) score += h * h;
    if (score > sample * (sample / 256 + 3)) return false;
    u32 seen[1024]{};
    unsigned matches = 0;
    for (unsigned i = 0; i < sample; i += 4) {
        u32 v;
        memcpy(&v, data + i, 4);
        u32 slot = (v * 2654435761u) >> 22;
        if (seen[slot] == v && ++matches >= 3) return false;
        seen[slot] = v;
    }
    return true;
}

bool random_block(const byte* data, u32 length) {
    return length >= 128 * KiB && random_sample(data) && random_sample(data + (length - sample) / 2) &&
           random_sample(data + length - sample);
}

// ZIP/7Z require a single method per member. Before choosing Copy for a
// whole large file, check samples throughout, including each segment.
bool incompressible(const Entry& e, const Job& job) {
    File src(e.path, &e);
    byte input[sample];
    for (u64 pos = 0; pos + sample <= e.size; pos += segment) {
        job.check();
        src.read(pos, input, sample);
        if (!random_sample(input)) return false;
    }
    for (u64 pos : {(e.size - sample) / 2, e.size - sample}) {
        src.read(pos, input, sample);
        if (!random_sample(input)) return false;
    }
    return true;
}

// If one part of a Deflate member is incompressible it must still be
// encoded as stored Deflate blocks. A whole incompressible file can use Copy.
u32 stored_blocks(const byte* in, u32 length, byte* out, bool more) {
    auto begin = out;
    while (length) {
        u32 n = std::min<u32>(length, 65535);
        *out++ = (!more && length == n) ? 1 : 0;
        *out++ = (byte)n;
        *out++ = (byte)(n >> 8);
        *out++ = (byte)~n;
        *out++ = (byte)(~n >> 8);
        memcpy(out, in, n);
        in += n;
        out += n;
        length -= n;
    }
    if (more) {
        constexpr byte pad[] = {0, 0, 0, 255, 255, 0, 0, 0, 255, 255};
        memcpy(out, pad, sizeof(pad));
        out += sizeof(pad);
    }
    return (u32)(out - begin);
}

int strength(Level level, Format fmt) {
    bool moa = fmt == Format::Moa;
    switch (level) {
    case Level::Store:
        return 0;
    case Level::Fast:
        return moa ? 3 : 1;
    case Level::Normal:
        return moa ? 7 : 6;
    case Level::Max:
        return moa ? 19 : 10;
    case Level::Turbo:
        return 1;
    }
    throw Fallback;
}

// A bounded solid folder avoids paying for a fresh dictionary on every short
// file. Keep one CRC per member and independently encode separate folders.
void pack_groups(Job& job, Archive& a, Sink& sink) {
    vector<u32> files;
    u32 largest = 0;
    for (u32 i = 0; i < a.entries.size(); ++i) {
        job.check();
        auto& e = a.entries[i];
        if (!e.size) {
            if (!e.directory()) {
                File verify(e.path, &e);
            }
            continue;
        }
        if (a.groups.empty() || a.groups.back().raw + e.size > segment) {
            a.groups.emplace_back();
            a.groups.back().offset = files.size();
        }
        auto& group = a.groups.back();
        group.raw += (u32)e.size;
        ++group.members;
        files.push_back(i);
        largest = std::max(largest, group.raw);
    }
    a.blocks.resize(files.size());
    Pool pool(job);
    u32 threads =
        std::min(concurrency(a.total, largest, 11), std::max(1u, 256 * MiB / (3 * largest + 16 * MiB)));
    pool.run(a.groups.size(), threads, [&](size_t i, Worker& worker) {
        auto& g = a.groups[i];
        byte* raw = worker.input.grow(g.raw);
        u32 pos = 0;
        for (u32 k = 0; k < g.members; ++k) {
            job.check();
            size_t index = g.offset + k;
            auto& e = a.entries[files[index]];
            auto& b = a.blocks[index];
            b.raw = (u32)e.size;
            File src(e.path, &e);
            src.read(0, raw + pos, b.raw);
            b.crc = checksum(raw + pos, b.raw);
            pos += b.raw;
        }
        require(pos == g.raw);
        job.check();
        if (!random_block(raw, g.raw)) g.stored = pack_lzma(g, raw, worker.output.grow(g.raw));
        auto data = g.stored ? worker.output.ptr.get() : raw;
        if (!g.stored) g.stored = g.raw;
        auto crc = checksum(data, g.stored);
        pool.publish(i, [&] {
            sink.write(data, g.stored, crc);
            job.advance(g.raw, a.total, a.entries[files[g.offset]].name);
        });
    });
}
} // namespace

wstring create(Job& job, const wstring& target, int count, const wchar_t* const* paths) {
    Archive a(kind(target));
    bool moa = a.format == Format::Moa, zip = a.format == Format::Zip;
    support(count > 0 && !(zip && job.level == Level::Turbo));
    support(Names::valid(leaf(target)));
    auto path = extended(target);
    if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES)
        fail(L"같은 이름의 파일이나 폴더가 이미 있습니다. " + target);
    job.report(0, L"압축할 항목 확인 중");
    a.scan(count, paths, job);
    if (a.format == Format::Seven && job.level == Level::Max && a.total &&
        std::all_of(a.entries.begin(), a.entries.end(), [](const Entry& e) { return e.size <= 16 * MiB; })) {
        Stage stage(parent(target), false);
        Sink sink(stage.path());
        stage.ownFile();
        sink.write(Bytes(32));
        pack_groups(job, a, sink);
        job.check();
        write_seven(sink, a);
        sink.finish(0, true);
        job.check();
        stage.publish(path, job);
        return target;
    }
    if (zip) support(a.entries.size() < 65535 && a.total < UINT32_MAX - maxIndex);
    int level = strength(job.level, a.format);
    Method method = !level ? Method::Store : moa ? Method::Zstd : Method::Deflate;
    u32 chunk = moa && level > 3 ? (level >= 16 ? 8 * MiB : 4 * MiB) : segment;
    vector<Task> tasks;
    u32 largest = 0;
    for (u32 i = 0; i < a.entries.size(); ++i) {
        auto& e = a.entries[i];
        support(moa || e.size < UINT32_MAX - 4 * MiB);
        job.check();
        Method encoding = method;
        if (level && !moa && e.size > segment && incompressible(e, job)) encoding = Method::Store;
        e.first = (u32)a.blocks.size();
        for (u64 offset = 0; offset < e.size;) {
            support(a.blocks.size() < maxBlocks);
            u32 n = (u32)std::min<u64>(chunk, e.size - offset);
            support(tasks.size() < maxBlocks);
            tasks.push_back({i, e.count++, offset, n, encoding});
            largest = std::max(largest, n);
            if (moa || !offset) a.blocks.emplace_back();
            offset += n;
        }
        if (!e.size) tasks.push_back({i, 0, 0, 0, Method::Store});
    }
    Stage stage(parent(target), false);
    Sink sink(stage.path());
    stage.ownFile();
    if (moa) sink.write(Bytes{'M', 'O', 'A', 0x1a, 1, 0, 13, 10});
    if (a.format == Format::Seven) sink.write(Bytes(32));

    std::unordered_map<u64, u32> known;
    Pool pool(job);
    pool.run(tasks.size(), concurrency(a.total, largest, level), [&](size_t i, Worker& worker) {
        const auto& task = tasks[i];
        auto& e = a.entries[task.index];
        bool multiple = !moa && e.count > 1;
        bool more = multiple && task.part + 1 < e.count;
        // A ZIP entry has both local and central headers. Convert the time
        // once, outside the ordered writer, even if the local header is patched.
        if (zip && !task.part) e.dosTime = dos_time(e.modified);
        Block b;
        const byte* content = nullptr;
        u32 storedCrc = 0;
        if (!e.directory()) {
            auto raw = worker.input.grow(task.count);
            if (worker.source != &e) {
                worker.reader.emplace(e.path, &e);
                worker.source = &e;
            }
            worker.reader->read(task.start, raw, task.count);
            if (task.part + 1 >= e.count) {
                worker.reader.reset();
                worker.source = nullptr;
            }
            b.raw = task.count;
            b.crc = checksum(raw, task.count);
            job.check();
            if (task.count && task.method != Method::Store) {
                auto dst = worker.output.grow(task.count + 512);
                if (!random_block(raw, b.raw))
                    b.stored = worker.codec.encode(task.method, raw, b.raw, dst, level, more);
                if (multiple && !b.stored) b.stored = stored_blocks(raw, b.raw, dst, more);
                if (b.stored) {
                    b.method = task.method;
                    content = dst;
                    storedCrc = checksum(dst, b.stored);
                }
            }
            if (!b.stored) {
                b.stored = b.raw;
                content = raw;
                storedCrc = b.crc;
            }
        }
        pool.publish(i, [&] {
            if (zip && !task.part) {
                e.offset = sink.tell();
                write_local(sink, e, b);
            }
            if (b.raw) {
                u32 at = e.first + (moa ? task.part : 0);
                b.offset = sink.tell();
                if (moa && b.raw >= 4096) {
                    // CRC only finds candidates. Compare every stored byte
                    // before replacing a block by a reference.
                    u64 key = (u64(b.crc) << 32) | b.raw;
                    auto [it, fresh] = known.try_emplace(key, at);
                    if (!fresh) {
                        auto& prior = a.blocks[it->second];
                        if (prior.stored == b.stored && sink.equal(prior.offset, content, b.stored))
                            b.reference = (int)it->second;
                    }
                }
                if (b.reference < 0) sink.write(content, b.stored, storedCrc);
                if (!multiple || task.part == 0)
                    a.blocks[at] = b;
                else {
                    auto& whole = a.blocks[at];
                    require(whole.method == b.method && b.stored < UINT32_MAX - whole.stored);
                    whole.crc = join_crc(whole.crc, b.crc, b.raw);
                    whole.raw += b.raw;
                    whole.stored += b.stored;
                    if (!more && zip) {
                        u64 end = sink.tell();
                        sink.seek(e.offset);
                        write_local(sink, e, whole);
                        sink.seek(end);
                    }
                }
            }
            job.advance(task.count, a.total, e.name);
        });
    });
    job.check();
    if (moa)
        write_moa(sink, a);
    else if (zip)
        write_zip(sink, a);
    else
        write_seven(sink, a);
    sink.finish(0, true);
    job.check();
    stage.publish(path, job);
    return target;
}

// Look for two consecutive DEFLATE sync blocks. These are hints only.
// Independently decode each span, check its exact compressed and output
// sizes, and combine the CRCs in stream order. A false candidate can always
// be retried by the streaming compatibility reader.
bool split_member(const File& source, Archive& a, Entry& entry) {
    const Block original = a.blocks[entry.first];
    if (original.raw <= segment) return false;
    vector<Block> parts;
    u64 offset = original.offset;
    u32 bytesLeft = original.raw;
    if (original.method == Method::Store) {
        while (bytesLeft) {
            u32 size = std::min(bytesLeft, segment);
            parts.push_back({offset, size, size});
            offset += size;
            bytesLeft -= size;
        }
    } else if (original.method == Method::Deflate) {
        constexpr byte marker[] = {0, 0, 255, 255, 0, 0, 0, 255, 255};
        constexpr u32 overlap = sizeof(marker) - 1;
        const u64 end = original.offset + original.stored;
        Bytes buf(std::min(original.stored, 512 * KiB) + overlap);
        u32 tail = 0;
        for (u64 pos = offset; pos < end && bytesLeft > segment;) {
            u32 size = (u32)std::min<u64>(512 * KiB, end - pos);
            source.read(pos, buf.data() + tail, size);
            auto first = buf.data(), last = first + size + tail;
            for (auto p = first; (size_t)(last - p) >= sizeof(marker) && bytesLeft > segment;) {
                p = static_cast<byte*>(std::memchr(p, 255, (size_t)(last - p)));
                if (!p || last - p < 7) break;
                if (p - first >= 2 && !std::memcmp(p - 2, marker, sizeof(marker))) {
                    u64 next = pos - tail + (p - first) + 7;
                    if (next <= offset + 9 || next - offset > segment + 512 || next >= end) return false;
                    parts.push_back({offset, segment, (u32)(next - offset), 0, Method::Fragment});
                    offset = next;
                    bytesLeft -= segment;
                    p += 7;
                } else
                    ++p;
            }
            pos += size;
            if (pos > offset + segment + 512) return false;
            tail = std::min<u32>((u32)(last - first), overlap);
            std::memmove(first, last - tail, tail);
        }
        if (bytesLeft > segment || end <= offset || end - offset > segment + 512) return false;
        parts.push_back({offset, bytesLeft, (u32)(end - offset), 0, Method::Deflate});
    } else
        return false;
    support(a.blocks.size() + parts.size() <= maxBlocks);
    entry.first = (u32)a.blocks.size();
    entry.count = (u32)parts.size();
    entry.joined = true;
    entry.crc = original.crc;
    a.blocks.insert(a.blocks.end(), parts.begin(), parts.end());
    return true;
}

byte* decode(const File& file, const Block& b, Worker& w, bool joined) {
    auto data = w.input.grow(b.stored + 5);
    file.read(b.offset, data, b.stored);
    auto raw = b.method == Method::Store ? data : w.output.grow(b.raw);
    try {
        if (b.method == Method::Fragment) {
            // Terminate just the copy in this worker. All archive bytes
            // remain unchanged, including the two sync blocks.
            constexpr byte last[] = {1, 0, 0, 255, 255};
            std::memcpy(data + b.stored, last, 5);
            auto fragment = b;
            fragment.stored += 5;
            w.codec.decode(fragment, data, raw);
        } else
            w.codec.decode(b, data, raw);
        return raw;
    } catch (const Failure&) {
        if (joined) throw Fallback;
        throw;
    }
}

// Collect just the selected coder groups. For a shared solid stream we
// have to decode earlier files as well, but only selected names are written.
vector<Storage> unpack_groups(Job& job, const File& file, const Archive& a) {
    vector<Storage> raw(a.groups.size()), packed(a.groups.size());
    if (a.groups.empty()) return raw;
    vector<Span> spans;
    u64 total = 0;
    u32 largest = 0;
    for (const auto& entry : a.entries) {
        if (!entry.count) continue;
        const auto& b = a.blocks[entry.first];
        if (b.method != Method::Solid || raw[b.group].ptr) continue;
        auto& group = a.groups[b.group];
        total += group.raw;
        job.check();
        auto data = packed[b.group].grow(group.stored);
        file.read(group.offset, data, group.stored);
        raw[b.group].grow(group.raw);
        find_resets(group, data, b.group, spans);
    }
    for (const auto& span : spans) largest = std::max({largest, span.raw, span.stored});
    Pool pool(job);
    pool.run(spans.size(), concurrency(total, largest, 0), [&](size_t i, Worker& w) {
        auto& span = spans[i];
        Solid part = a.groups[span.group];
        part.raw = span.raw;
        part.stored = span.stored;
        auto data = packed[span.group].ptr.get() + span.input;
        if (!span.last) {
            // Supply a private LZMA2 end marker without modifying the next span.
            auto scratch = w.input.grow(span.stored + 1);
            memcpy(scratch, data, span.stored);
            scratch[part.stored++] = 0;
            data = scratch;
        }
        unpack_solid(part, data, raw[span.group].ptr.get() + span.output, &job);
    });
    return raw;
}

// A long legacy solid folder is consumed in order. For LZMA2 we can decode
// slices between dictionary resets in parallel and immediately reuse memory.
bool parallel_stream(Job& job, const File& file, const Solid& s, const Emit& emit) {
    if (s.properties != 0xff || s.raw < 4 * MiB || s.stored > 24 * MiB) return false;
    auto input = file.read(s.offset, s.stored);
    vector<Span> ranges;
    find_resets(s, input.data(), 0, ranges);
    if (ranges.size() < 2) return false;
    u32 largest = 0;
    for (const auto& r : ranges) largest = std::max({largest, r.raw, r.stored});
    if (largest > 8 * MiB) return false;
    const u32 workers = std::min(concurrency(s.raw, largest, 0), std::max(1u, (16 * MiB) / largest));
    if (workers < 2) return false;
    Pool pool(job);
    pool.run(ranges.size(), workers, [&](size_t i, Worker& w) {
        auto& range = ranges[i];
        Solid part = s;
        part.raw = range.raw;
        part.stored = range.stored;
        auto data = input.data() + range.input;
        if (!range.last) {
            auto scratch = w.input.grow(range.stored + 1);
            memcpy(scratch, data, range.stored);
            scratch[part.stored++] = 0;
            data = scratch;
        }
        auto result = w.output.grow(range.raw);
        unpack_solid(part, data, result, &job);
        pool.publish(i, [&] { emit(range.output, result, range.raw); });
    });
    return true;
}

void stream_groups(Job& job, const File& file, const Archive& a, Stage* stage) {
    vector<vector<u32>> indices(a.groups.size());
    for (u32 i = 0; i < a.entries.size(); ++i) {
        auto& entry = a.entries[i];
        if (!entry.count) continue;
        auto& b = a.blocks[entry.first];
        if (b.method == Method::Solid) indices[b.group].push_back(i);
    }
    u32 largest = 0;
    for (const auto& group : a.groups) largest = std::max(largest, std::min(group.raw, group.dictionary));
    const bool byGroup = a.groups.size() > 2 && largest <= 16 * MiB;
    u32 threads = byGroup ? std::max(1u, 64 * MiB / (2 * MiB + largest)) : 1;
    Pool pool(job);
    pool.run(indices.size(), std::min(threads, concurrency(a.total, MiB, 0)), [&](size_t i, Worker&) {
        if (!indices[i].empty()) stream_group(job, file, a, stage, a.groups[i], indices[i], !byGroup);
    });
}

void restore(Job& job, const File& file, Archive& a, Stage* stage, u32 largest) {
    u64 bytes = 0, workspace = 0;
    for (const auto& group : a.groups) {
        bytes += group.raw;
        workspace += u64(group.stored) + group.raw;
    }
    bool stream = bytes > 24 * MiB || workspace > 32 * MiB;
    vector<Storage> groups;
    if (stream)
        stream_groups(job, file, a, stage);
    else
        groups = unpack_groups(job, file, a);
    u32 workers = concurrency(a.total, largest, 0);
    // Large compressed blocks need one contiguous output buffer per worker.
    if (largest > segment) {
        const u32 target = a.format == Format::Moa ? (largest <= 4 * MiB ? 12 * MiB : 16 * MiB) : 20 * MiB;
        workers = std::min(workers, std::max(1u, target / largest));
    }
    if (a.entries.size() >= 128 && a.total / a.entries.size() < 64 * KiB) workers = std::min(workers, 8u);
    auto worker = [&](Entry& e, bool parallel, Worker* thread) {
        if (e.directory() || (stream && e.count && a.blocks[e.first].method == Method::Solid)) return;
        // A preview must arrive in order. An old shared MOA block can
        // instead require a partial first or last slice.
        vector<u64> offsets;
        if (parallel && workers > 1 && e.count >= 2 && !job.receive && !e.inBlock) {
            u64 pos = 0;
            offsets.reserve(e.count);
            for (u32 k = 0; k < e.count; ++k) {
                offsets.push_back(pos);
                pos += a.blocks[e.first + k].raw;
            }
            if (pos != e.size) offsets.clear();
        }
        std::unique_ptr<Sink> output;
        if (stage) output = stage->open(e, &e - a.entries.data(), !offsets.empty());
        u32 total = 0;
        u64 remaining = e.size;
        u32 inside = e.inBlock;
        auto publish = [&](const Block& b, const byte* raw, Worker& w) {
            u32 n = (u32)std::min<u64>(remaining, b.raw - inside);
            u32 expected = b.crc;
            if (n != b.raw) {
                // A legacy MOA block can contain adjacent files. Verify the
                // whole block once per worker, then verify each staged slice.
                if (w.verified != &b) {
                    if (checksum(raw, b.raw) != b.crc) invalid(L"무결성 검사에 실패했습니다. " + e.name);
                    w.verified = &b;
                    w.data = raw;
                }
                raw += inside;
                expected = checksum(raw, n);
            }
            const u32 crc = output ? output->writeChecked(raw, n) : checksum(raw, n);
            if (e.joined)
                total = join_crc(total, crc, n);
            else if (crc != expected)
                invalid(L"무결성 검사에 실패했습니다. " + e.name);
            if (job.receive && !job.receive(raw, (int)n, (int)e.size)) throw Cancelled;
            job.advance(n, a.total, e.name);
            remaining -= n;
            inside = 0;
        };
        auto load = [&](const Block& b, Worker& w) -> const byte* {
            if (w.verified == &b) return w.data;
            w.verified = nullptr;
            if (b.method == Method::Solid) return groups[b.group].ptr.get() + b.offset;
            return decode(file, b, w, e.joined);
        };
        // Full MOA blocks can be 8 MiB. Stream stored data and Zstandard
        // frames with small windows, checking each original block CRC.
        auto streamed = [](const Block& b) {
            return (b.method == Method::Store && b.raw > segment) || b.method == Method::StreamZstd;
        };
        auto streamBlock = [&](const Block& b, Worker& w, u64 offset) {
            w.verified = nullptr;
            byte* data = w.output.grow(segment);
            u32 crc = 0, pos = 0;
            auto consume = [&](u32 n) {
                job.check();
                u32 actual = !output           ? checksum(data, n)
                             : offsets.empty() ? output->writeChecked(data, n)
                                               : output->writeAt(offset + pos, data, n, w.event.get());
                crc = join_crc(crc, actual, n);
                job.advance(n, a.total, e.name);
                pos += n;
            };
            if (b.method == Method::StreamZstd) {
                auto input = w.input.grow(b.stored);
                file.read(b.offset, input, b.stored);
                w.codec.stream(b, input, data, consume);
            } else {
                while (pos < b.raw) {
                    u32 n = std::min(segment, b.raw - pos);
                    file.read(b.offset + pos, data, n);
                    consume(n);
                }
            }
            if (crc != b.crc) invalid(L"무결성 검사에 실패했습니다. " + e.name);
        };
        if (!offsets.empty()) {
            vector<u32> crcs(e.joined ? e.count : 0);
            Pool parts(job);
            parts.run(e.count, workers, [&](size_t i, Worker& w) {
                const auto& b = a.blocks[e.first + i];
                if (output && !w.event.valid()) {
                    w.event = Handle(CreateEventW(nullptr, TRUE, FALSE, nullptr));
                    if (!w.event.valid()) io_error(L"구간 저장 준비");
                }
                if (streamed(b) && !e.joined) return streamBlock(b, w, offsets[i]);
                auto raw = decode(file, b, w, e.joined);
                u32 actual =
                    output ? output->writeAt(offsets[i], raw, b.raw, w.event.get()) : checksum(raw, b.raw);
                if (e.joined)
                    crcs[i] = actual;
                else if (actual != b.crc)
                    invalid(L"무결성 검사에 실패했습니다. " + e.name);
                job.advance(b.raw, a.total, e.name);
            });
            if (e.joined)
                for (u32 k = 0; k < e.count; ++k) total = join_crc(total, crcs[k], a.blocks[e.first + k].raw);
            remaining = 0;
        } else if (parallel && workers > 1 && e.count >= 2) {
            Pool parts(job);
            parts.run(e.count, workers, [&](size_t i, Worker& w) {
                auto& b = a.blocks[e.first + i];
                auto raw = load(b, w);
                parts.publish(i, [&] { publish(b, raw, w); });
            });
        } else {
            for (u32 k = 0; k < e.count; ++k) {
                job.check();
                auto& b = a.blocks[e.first + k];
                if (streamed(b) && !e.joined && !job.receive && !inside && remaining >= b.raw) {
                    streamBlock(b, *thread, 0);
                    remaining -= b.raw;
                    continue;
                }
                publish(b, load(b, *thread), *thread);
            }
        }
        require(!remaining);
        if (e.joined && total != e.crc) invalid(L"무결성 검사에 실패했습니다. " + e.name);
        if (output) {
            output->finish(e.modified, false);
            stage->verify(e);
        }
    };
    u64 biggest = 0;
    for (const auto& e : a.entries)
        if (e.count > 1) biggest = std::max(biggest, e.size);
    if (biggest && biggest >= a.total - a.total / 4) {
        Worker thread;
        for (auto& e : a.entries) {
            job.check();
            worker(e, e.size == biggest, &thread);
        }
    } else {
        Pool pool(job);
        pool.run(a.entries.size(), workers, [&](size_t i, Worker& w) { worker(a.entries[i], false, &w); });
    }
}

wstring read(Job& job, const wstring& path, const wchar_t* folder) {
    Archive a(kind(path));
    auto source = extended(path);
    File file(source);
    job.report(0, leaf(path));
    if (a.format == Format::Seven)
        read_seven(file, a);
    else if (a.format == Format::Moa)
        read_moa(file, a);
    else
        read_zip(file, a);
    a.validate();

    if (job.action == Action::List) {
        if (job.list) {
            // Index -1 reports archive metadata from the same open handle.
            if (!job.list(-1, path.c_str(), a.total, file.length, 0, 0)) throw Cancelled;
            int index = 0;
            for (const auto& e : a.entries) {
                job.check();
                u64 packed = 0, remaining = e.size;
                for (u32 k = 0; k < e.count; ++k) {
                    auto& b = a.blocks[e.first + k];
                    if (b.method == Method::Solid && !b.stored) {
                        packed = UINT64_MAX;
                        break;
                    }
                    u64 from = k ? 0 : e.inBlock;
                    u64 n = std::min<u64>(remaining, b.raw - from);
                    if (b.reference < 0) packed += (from + n) * b.stored / b.raw - from * b.stored / b.raw;
                    remaining -= n;
                }
                if (!job.list(index++, e.name.c_str(), e.size, packed, e.modified, e.directory()))
                    throw Cancelled;
            }
            return {};
        }
        wstring type = a.format == Format::Seven ? L"7Z" : a.format == Format::Moa ? L"MOA" : L"ZIP";
        console(type + L"    MoaEngine    항목 " + std::to_wstring(a.entries.size()) +
                L"개\n    크기(바이트)  파일 경로");
        wstring lines;
        for (const auto& e : a.entries) {
            job.check();
            auto size = e.directory() ? L"<DIR>" : std::to_wstring(e.size);
            if (!lines.empty()) lines += L"\r\n";
            lines.append(size.size() < 16 ? 16 - size.size() : 0, L' ');
            lines += size + L"  " + e.name;
            if (lines.size() >= 8192) {
                console(lines);
                lines.clear();
            }
        }
        if (!lines.empty()) console(lines);
        return {};
    }
    // Preserve the original block index, including references to data from
    // unselected files. The entire namespace has already passed validation.
    if (job.selected) {
        a.total = 0;
        int previous = -1;
        for (int i = 0; i < job.selected; ++i) {
            int index = job.selection[i];
            require(index > previous && (size_t)index < a.entries.size());
            previous = index;
            if (i != index) a.entries[i] = std::move(a.entries[index]);
            a.total += a.entries[i].size;
        }
        a.entries.resize(job.selected);
    }
    if (job.action == Action::Preview) {
        require(a.entries.size() == 1 && job.receive);
        if (a.entries.front().directory()) invalid(L"폴더는 미리 볼 수 없습니다.");
        if (job.previewLimit < 0 || a.total > u64(job.previewLimit))
            invalid(L"미리 보기 용량을 초과했습니다.");
    }
    u32 largest = 0;
    for (auto& e : a.entries) {
        job.check();
        if (a.format != Format::Moa && e.count && a.blocks[e.first].method != Method::Solid) {
            const auto b = a.blocks[e.first];
            bool large = b.raw > 64 * MiB || b.stored > 64 * MiB;
            if (large || e.size > segment) {
                bool split = split_member(file, a, e);
                support(split || !large);
            }
        }
        u64 span = 0;
        for (u32 k = 0; k < e.count; ++k) {
            if ((k & 511) == 511) job.check();
            auto& b = a.blocks[e.first + k];
            if (b.method == Method::Solid) continue;
            span += b.raw;
            if (!job.receive && !e.inBlock && span <= e.size && b.method == Method::Zstd &&
                Codec::smallWindow(file, b)) {
                b.method = Method::StreamZstd;
                largest = std::max(largest, 2 * MiB);
            } else if (b.method == Method::Store && b.raw > segment && !job.receive)
                largest = std::max(largest, segment);
            else
                largest = std::max({largest, b.raw, b.stored});
        }
        if (a.format == Format::Moa && e.count && (e.inBlock || span != e.size))
            for (u32 k = 0; k < e.count; ++k) largest = std::max(largest, a.blocks[e.first + k].raw);
    }
    std::unique_ptr<Stage> stage;
    if (job.action == Action::Extract) {
        stage = std::make_unique<Stage>(absolute(folder ? folder : L"."), true);
        stage->prepare(a, source, job);
    }
    restore(job, file, a, stage.get(), largest);
    job.check();
    if (stage) return stage->extract(a, path, job);
    return L"검사 완료  " + path;
}

int run(Job& job, const wchar_t* path, int count, const wchar_t* const* inputs, const wchar_t* folder,
        wstring& result) {
    try {
        auto source = absolute(path);
        result =
            job.action == Action::Create ? create(job, source, count, inputs) : read(job, source, folder);
        return Success;
    } catch (Status status) {
        return status;
    } catch (const Failure& e) {
        result = e.what;
        return job.action == Action::Create ? Error : e.kind;
    } catch (const std::bad_alloc&) {
        result = L"메모리가 부족합니다.";
    } catch (...) {
        result = L"파일 작업을 완료하지 못했습니다.";
    }
    return Error;
}
} // namespace moa
