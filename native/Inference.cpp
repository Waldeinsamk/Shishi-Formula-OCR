// SPDX-License-Identifier: AGPL-3.0-only
// TeXlet 本地公式识别引擎。由 C# 后台任务调用，不访问网络、剪贴板或窗口。
// 对应随程序提供的 onnx_meta.json 和 tokenizer_meta.json。替换模型时须核对接口。
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <limits>
#include <memory>
#include <mutex>
#include <numeric>
#include <stdexcept>
#include <thread>
#include <utility>
#include <vector>
#include <onnxruntime_cxx_api.h>

namespace {
// 固定使用 TeXlet int8 的单通道输入与两层缓存。分词器的编号由上层映射回 LaTeX。
constexpr int Side = 384, Vocabulary = 732, MaxSteps = 1024;
constexpr int Bos = 0, Pad = 1, Eos = 2;
constexpr int NoEnd = -2, Loop = -3;
constexpr int MetricCount = 3;
constexpr const char* EncoderInputs[] = {"pixel_values"};
constexpr const char* EncoderOutputs[] = {"cross_k_0", "cross_v_0", "cross_k_1", "cross_v_1"};
constexpr const char* DecoderInputs[] = {
    "input_ids", "past_k_0", "past_v_0", "past_k_1", "past_v_1",
    "cross_k_0", "cross_v_0", "cross_k_1", "cross_v_1"
};
constexpr const char* DecoderOutputs[] = {
    "logits", "present_k_0", "present_v_0", "present_k_1", "present_v_1"
};

// 计算当前首选词元的自然对数概率。先减去最大值，再把首选项的 exp(0) 交给
// log1p 处理，以避免较大正数溢出及其余概率很小时的舍入损失。其他并列最大值仍计入总和。
double bestLogProbability(const float* scores, const float* best) {
    const double top = static_cast<double>(*best);
    double others = 0.0;
    for (int i = 0; i < Vocabulary; ++i) {
        if (scores + i != best) others += std::exp(static_cast<double>(scores[i]) - top);
    }
    if (!std::isfinite(others)) throw std::runtime_error("公式识别得到异常数值。");
    return -std::log1p(others);
}

// 仅在输出 EOS 后汇总，样本至少含一个结束符。按从小到大排序，最弱一成的个数向上取整。
// 三项只用于相同模型下比较候选，不能视为公式正确率。
void summarize(std::vector<double>& logs, float* metrics) {
    std::sort(logs.begin(), logs.end());
    const size_t tail = (logs.size() + 9) / 10;
    metrics[0] = static_cast<float>(std::accumulate(logs.begin(), logs.end(), 0.0) / logs.size());
    metrics[1] = static_cast<float>(logs.front());
    metrics[2] = static_cast<float>(std::accumulate(logs.begin(), logs.begin() + tail, 0.0) / tail);
}

// 检测解码退化。仅当尾部一个短片段持续重复足够多次才中止，避免误伤常见的重复上下标。
// 对非单字符周期同时要求较长的连续跨度，保留短矩阵和正常数值中的重复数字。
bool repeats(const int* ids, int count) {
    if (count < 32) return false;
    for (int period = 1; period <= 16; ++period) {
        const int span = period == 1 ? 32 : std::max(96, 16 * period);
        if (count < span) continue;
        if (std::equal(ids + count - span, ids + count - period, ids + count - span + period))
            return true;
    }
    return false;
}

// 错误缓冲区归调用方所有。按 UTF-8 字符边界截短，保证有终止符。
void writeError(char* dest, int size, const char* message) noexcept {
    if (!dest || size <= 0) return;
    size_t n = std::min(std::strlen(message), static_cast<size_t>(size - 1));
    while (n && (static_cast<unsigned char>(message[n]) & 0xc0) == 0x80) --n;
    std::memcpy(dest, message, n);
    dest[n] = '\0';
}

// 将计算线程限制在四个以内。等待下一次截图期间，线程休眠以降低后台占用。
Ort::SessionOptions makeOptions() {
    Ort::SessionOptions options;
    const auto threads = std::clamp(std::thread::hardware_concurrency(), 1u, 4u);
    options.SetIntraOpNumThreads(static_cast<int>(threads));
    options.SetExecutionMode(ORT_SEQUENTIAL);
    options.SetGraphOptimizationLevel(ORT_ENABLE_ALL);
    options.AddConfigEntry("session.intra_op.allow_spinning", "0");
    return options;
}

// 每个模型目录对应一对会话。成员按声明的逆序释放，环境始终比会话活得久。
struct Engine {
    const std::filesystem::path path;
    Ort::Env env{ORT_LOGGING_LEVEL_ERROR, "FormulaOCR"};
    Ort::SessionOptions options{makeOptions()};
    Ort::Session encoder, decoder;

    explicit Engine(const std::filesystem::path& directory)
        : path(directory),
          encoder(env, (path / L"encoder.onnx").c_str(), options),
          decoder(env, (path / L"decoder.onnx").c_str(), options) {}

    int recognize(const float* pixels, int* tokens, int capacity, float* metrics, int metricCount) {
        // 输入由 C# 预先归一化，并在本次同步调用期间固定内存。ORT 只读这块缓冲区。
        const auto memory = Ort::MemoryInfo::CreateCpu(OrtArenaAllocator, OrtMemTypeDefault);
        const Ort::RunOptions run{nullptr};
        constexpr int64_t imageShape[] = {1, 1, Side, Side};
        auto image = Ort::Value::CreateTensor<float>(memory, const_cast<float*>(pixels),
                                                     Side * Side, imageShape, 4);
        auto cross = encoder.Run(run, EncoderInputs, &image, 1, EncoderOutputs, 4);

        // 初始自注意力缓存的序列长度为零。后续每轮只输入上一个词元，不重复编码图像。
        constexpr int64_t tokenShape[] = {1, 1};
        constexpr int64_t emptyShape[] = {1, 16, 0, 24};
        int64_t previous = Bos;
        float empty = 0;
        std::vector<Ort::Value> inputs;
        inputs.reserve(9);
        inputs.emplace_back(Ort::Value::CreateTensor<int64_t>(memory, &previous, 1, tokenShape, 2));
        for (int i = 0; i < 4; ++i)
            inputs.emplace_back(Ort::Value::CreateTensor<float>(memory, &empty, 0, emptyShape, 4));
        for (auto& item : cross) inputs.emplace_back(std::move(item));

        // 每次调用的评分缓冲区独立。旧入口不分配词元日志，也不计算对数概率。
        std::vector<double> logs;
        if (metrics) logs.reserve(MaxSteps);

        // 逐轮选择分数最高的词元，检查输出规格和数值，防止错误模型越界读取。
        int written = 0, skipped = 0;
        for (int step = 0; step < MaxSteps; ++step) {
            auto results = decoder.Run(run, DecoderInputs, inputs.data(), inputs.size(),
                                       DecoderOutputs, 5);
            const auto info = results[0].GetTensorTypeAndShapeInfo();
            if (info.GetElementType() != ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT ||
                info.GetElementCount() != Vocabulary)
                throw std::runtime_error("解码器输出与 TeXlet 词表不匹配。");
            const auto* scores = results[0].GetTensorData<float>();
            const auto* best = std::max_element(scores, scores + Vocabulary);
            if (!std::isfinite(*best)) throw std::runtime_error("公式识别得到异常数值。");
            previous = best - scores;

            // 与返回值的词元序列对齐，额外包含 EOS 的概率，忽略过滤掉的 BOS 和 PAD。
            if (metrics && previous != Bos && previous != Pad) {
                logs.push_back(bestLogProbability(scores, best));
                // 扩展缓冲区还记录每个可见词元的概率、第二候选和分差，用于符号复核。
                // 老接口只传 3 个数时仍沿用原有的整式统计。
                if (previous != Eos && written < capacity && capacity <= (metricCount - 3) / 3) {
                    int second = previous == 0 ? 1 : 0;
                    for (int j=0; j<Vocabulary; ++j)
                        if (j!=previous && scores[j]>scores[second]) second=j;
                    float* row = metrics + 3 + 3*written;
                    row[0]=static_cast<float>(std::exp(logs.back()));
                    row[1]=static_cast<float>(second);
                    row[2]=std::exp(scores[second]-*best);
                }
            }
            if (previous == Eos) {
                if (metrics) summarize(logs, metrics);
                return written;
            }

            // 控制词元不传给界面。每轮将新缓存的所有权移交给输入，自动回收旧缓存。
            if (previous != Bos && previous != Pad) {
                skipped = 0;
                if (written >= capacity) return NoEnd;
                tokens[written++] = static_cast<int>(previous);
                if (repeats(tokens, written)) return Loop;
            } else if (++skipped >= 12) return Loop;
            for (int i = 1; i <= 4; ++i) inputs[i] = std::move(results[i]);
        }
        // 模型没有输出结束标志时，避免将截断的表达式当作完整公式。
        return NoEnd;
    }
};

// 首次使用时加载，失败允许重试。仅保护会话的创建和切换，每次解码都有独立缓存。
std::shared_ptr<Engine> getEngine(const wchar_t* directory) {
    static std::mutex guard;
    static std::shared_ptr<Engine> cached;
    const auto path = std::filesystem::absolute(directory).lexically_normal();
    const std::lock_guard<std::mutex> lock(guard);
    if (!cached || cached->path != path) cached = std::make_shared<Engine>(path);
    return cached;
}
// 两个入口共用输入校验、异常转换及会话缓存。传入空 metrics 时只做原有识别。
int runRecognition(
    const wchar_t* modelDir, const float* pixels, int* tokens, int capacity,
    char* error, int errorLength, float* metrics, int metricCount) noexcept {
    writeError(error, errorLength, "");
    try {
        if (!modelDir || !*modelDir || !pixels || !tokens || capacity <= 0)
            throw std::invalid_argument("请提供模型目录、图片和有效的输出缓冲区。");
        const int count = getEngine(modelDir)->recognize(pixels, tokens, capacity, metrics, metricCount);
        if (count == NoEnd) writeError(error, errorLength, "模型未在生成上限内结束。");
        if (count == Loop) writeError(error, errorLength, "检测到异常重复输出。");
        return count;
    } catch (const std::exception& ex) {
        // 运行库会抛出 C++ 异常。转换为 UTF-8 错误信息，避免异常跨越托管边界。
        writeError(error, errorLength, ex.what());
    } catch (...) {
        writeError(error, errorLength, "本地识别引擎遇到未知错误。");
    }
    return -1;
}
} // namespace

// C# P/Invoke 原入口。非负数为完整结果，-2 表示未结束，-3 表示重复，-1 表示运行错误。
// 调用方提供 384 × 384 个 float、capacity 个 int 和 errorLength 个错误字节。
extern "C" __declspec(dllexport) int __cdecl Recognize(
    const wchar_t* modelDir, const float* pixels, int* tokens, int capacity,
    char* error, int errorLength) noexcept {
    return runRecognition(modelDir, pixels, tokens, capacity, error, errorLength, nullptr, 0);
}

// 新入口的前六个参数及返回值与 Recognize 相同。调用方另提供至少三个 float，
// 依次接收平均对数概率、最低对数概率、最低 10% 的平均对数概率。失败时不得参与排序。
extern "C" __declspec(dllexport) int __cdecl RecognizeScored(
    const wchar_t* modelDir, const float* pixels, int* tokens, int capacity,
    char* error, int errorLength, float* metrics, int metricCount) noexcept {
    if (!metrics || metricCount < MetricCount) {
        writeError(error, errorLength, "请提供至少三个浮点数的评分缓冲区。");
        return -1;
    }
    // 将上一次调用可能留下的分值置为负无穷，直到本次解码完整结束才写入有效值。
    std::fill_n(metrics, MetricCount, -std::numeric_limits<float>::infinity());
    return runRecognition(modelDir, pixels, tokens, capacity, error, errorLength, metrics, metricCount);
}
