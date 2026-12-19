#include "CoreCLRHostLoader.hpp"

#include <rometadata.h>
#include <rometadataapi.h>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <exception>
#include <format>
#include <memory>
#include <map>
#include <span>
#include <utility>
#include <vector>

namespace CoreCLRHostLoader
{
    namespace
    {
        constexpr std::wstring_view AssemblyMetadataAttributeName =
            L"System.Reflection.AssemblyMetadataAttribute";

        constexpr std::wstring_view RoleKey = L"CCHL.Role";
        constexpr std::wstring_view ContractIdKey = L"CCHL.ContractId";
        constexpr std::wstring_view EntryTypeKey = L"CCHL.EntryType";
        constexpr std::wstring_view EntryMethodKey =
            L"CCHL.EntryMethod";

        struct ReleaseInterface final
        {
            void operator()(IUnknown* value) const noexcept { value->Release(); }
        };

        template <typename T>
        using ComOwner = std::unique_ptr<T, ReleaseInterface>;

        class MetadataEnumeration final
        {
        public:
            explicit MetadataEnumeration(IMetaDataImport* metadata) noexcept
                : m_metadata(metadata)
            {
            }

            ~MetadataEnumeration()
            {
                if (m_metadata != nullptr && m_handle != nullptr)
                {
                    m_metadata->CloseEnum(m_handle);
                }
            }

            MetadataEnumeration(const MetadataEnumeration&) = delete;
            MetadataEnumeration& operator=(const MetadataEnumeration&) = delete;
            MetadataEnumeration(MetadataEnumeration&&) = delete;
            MetadataEnumeration& operator=(MetadataEnumeration&&) = delete;

            [[nodiscard]]
            HCORENUM* Address() noexcept
            {
                return &m_handle;
            }

        private:
            IMetaDataImport* m_metadata;
            HCORENUM m_handle = nullptr;
        };

        class AttributeBlobReader final
        {
        public:
            explicit AttributeBlobReader(
                std::span<const std::uint8_t> bytes) noexcept
                : m_bytes(bytes)
            {
            }

            [[nodiscard]]
            bool ReadUInt16(std::uint16_t& value) noexcept
            {
                if (m_offset > m_bytes.size() ||
                    m_bytes.size() - m_offset < sizeof(std::uint16_t))
                {
                    return false;
                }

                value = static_cast<std::uint16_t>(m_bytes[m_offset]) |
                    static_cast<std::uint16_t>(
                        static_cast<std::uint16_t>(
                            m_bytes[m_offset + 1]) << 8);
                m_offset += sizeof(std::uint16_t);
                return true;
            }

            [[nodiscard]]
            bool ReadString(std::wstring& value)
            {
                if (m_offset >= m_bytes.size() || m_bytes[m_offset] == 0xFF)
                {
                    return false;
                }

                std::uint32_t length{};
                if (!ReadCompressedUInt(length) || length > m_bytes.size() - m_offset)
                    return false;
                const auto segment = m_bytes.subspan(m_offset, length);
                auto decoded = DecodeUtf8({reinterpret_cast<const char*>(segment.data()), segment.size()});
                if (!decoded) return false;
                value = std::move(*decoded);
                m_offset += length;
                return true;
            }

            [[nodiscard]]
            bool AtEnd() const noexcept
            {
                return m_offset == m_bytes.size();
            }

        private:
            [[nodiscard]]
            bool ReadCompressedUInt(std::uint32_t& value) noexcept
            {
                if (m_offset >= m_bytes.size())
                {
                    return false;
                }

                const std::uint8_t first = m_bytes[m_offset++];
                if ((first & 0x80u) == 0)
                {
                    value = first;
                    return true;
                }

                if ((first & 0xC0u) == 0x80u)
                {
                    if (m_offset >= m_bytes.size())
                    {
                        return false;
                    }
                    value =
                        (static_cast<std::uint32_t>(first & 0x3Fu) << 8) |
                        m_bytes[m_offset++];
                    return true;
                }

                if ((first & 0xE0u) == 0xC0u)
                {
                    if (m_offset > m_bytes.size() ||
                        m_bytes.size() - m_offset < 3)
                    {
                        return false;
                    }
                    value =
                        (static_cast<std::uint32_t>(first & 0x1Fu) << 24) |
                        (static_cast<std::uint32_t>(
                            m_bytes[m_offset]) << 16) |
                        (static_cast<std::uint32_t>(
                            m_bytes[m_offset + 1]) << 8) |
                        static_cast<std::uint32_t>(m_bytes[m_offset + 2]);
                    m_offset += 3;
                    return true;
                }

                return false;
            }

            std::span<const std::uint8_t> m_bytes;
            std::size_t m_offset = 0;
        };

        using MetadataValues =
            std::map<std::wstring, std::wstring, std::less<>>;

        [[nodiscard]]
        bool IsDllPath(const std::filesystem::path& path)
        {
            return CompareStringOrdinal(path.extension().c_str(), -1, L".dll", -1, TRUE) == CSTR_EQUAL;
        }

        [[nodiscard]]
        bool IsSupportedText(std::wstring_view value) noexcept
        {
            return !value.empty() && value.size() <= 1024 &&
                std::ranges::none_of(value, [](wchar_t character)
                {
                    return character < 0x20;
                });
        }

        [[nodiscard]]
        bool IsAssemblyMetadataConstructor(
            IMetaDataImport* metadata,
            mdToken constructorToken)
        {
            if (metadata == nullptr ||
                TypeFromToken(constructorToken) != mdtMemberRef)
            {
                return false;
            }

            mdToken parent = mdTokenNil;
            std::array<wchar_t, 32> memberName{};
            ULONG memberNameLength = 0;
            PCCOR_SIGNATURE signature = nullptr;
            ULONG signatureSize = 0;
            HRESULT status = metadata->GetMemberRefProps(
                static_cast<mdMemberRef>(constructorToken),
                &parent,
                memberName.data(),
                static_cast<ULONG>(memberName.size()),
                &memberNameLength,
                &signature,
                &signatureSize);
            if (FAILED(status) ||
                std::wstring_view(memberName.data()) != L".ctor" ||
                TypeFromToken(parent) != mdtTypeRef)
            {
                return false;
            }

            mdToken resolutionScope = mdTokenNil;
            std::array<wchar_t, 128> typeName{};
            ULONG typeNameLength = 0;
            status = metadata->GetTypeRefProps(
                static_cast<mdTypeRef>(parent),
                &resolutionScope,
                typeName.data(),
                static_cast<ULONG>(typeName.size()),
                &typeNameLength);
            return SUCCEEDED(status) &&
                std::wstring_view(typeName.data()) ==
                    AssemblyMetadataAttributeName;
        }

        [[nodiscard]]
        HostResult<MetadataValues> ReadAssemblyMetadata(
            IMetaDataImport* metadata,
            mdAssembly assemblyToken,
            const std::filesystem::path& path)
        {
            MetadataValues values;
            MetadataEnumeration enumeration(metadata);
            std::array<mdCustomAttribute, 16> attributes{};

            for (;;)
            {
                ULONG count = 0;
                const HRESULT status = metadata->EnumCustomAttributes(
                    enumeration.Address(),
                    assemblyToken,
                    0,
                    attributes.data(),
                    static_cast<ULONG>(attributes.size()),
                    &count);
                if (FAILED(status))
                {
                    return std::unexpected(
                        L"Assembly metadata could not be enumerated in " +
                        path.filename().wstring() + L".");
                }

                for (ULONG index = 0; index < count; ++index)
                {
                    mdToken owner = mdTokenNil;
                    mdToken constructor = mdTokenNil;
                    const void* rawBlob = nullptr;
                    ULONG blobSize = 0;
                    const HRESULT propertiesStatus =
                        metadata->GetCustomAttributeProps(
                            attributes[index],
                            &owner,
                            &constructor,
                            &rawBlob,
                            &blobSize);
                    if (FAILED(propertiesStatus) || owner != assemblyToken)
                    {
                        return std::unexpected(
                            L"A custom attribute could not be read from " +
                            path.filename().wstring() + L".");
                    }

                    if (!IsAssemblyMetadataConstructor(
                            metadata,
                            constructor))
                    {
                        continue;
                    }

                    if (rawBlob == nullptr || blobSize == 0)
                    {
                        return std::unexpected(
                            L"An assembly metadata attribute is empty in " +
                            path.filename().wstring() + L".");
                    }

                    AttributeBlobReader reader(
                        std::span<const std::uint8_t>(
                            static_cast<const std::uint8_t*>(rawBlob),
                            blobSize));
                    std::uint16_t prolog = 0;
                    std::wstring key;
                    std::wstring value;
                    std::uint16_t namedArgumentCount = 0;
                    if (!reader.ReadUInt16(prolog) || prolog != 1 ||
                        !reader.ReadString(key) ||
                        !reader.ReadString(value) ||
                        !reader.ReadUInt16(namedArgumentCount) ||
                        namedArgumentCount != 0 ||
                        !reader.AtEnd())
                    {
                        return std::unexpected(
                            L"An assembly metadata attribute is malformed in " +
                            path.filename().wstring() + L".");
                    }

                    if (key.starts_with(L"CCHL.") &&
                        !values.emplace(
                            std::move(key),
                            std::move(value)).second)
                    {
                        return std::unexpected(
                            L"A CCHL assembly metadata key is duplicated in " +
                            path.filename().wstring() + L".");
                    }
                }

                if (count < static_cast<ULONG>(attributes.size()))
                {
                    break;
                }
            }

            return values;
        }

        [[nodiscard]]
        const std::wstring* FindValue(
            const MetadataValues& values,
            std::wstring_view key) noexcept
        {
            const auto found = values.find(key);
            return found == values.end() ? nullptr : &found->second;
        }

        struct DiscoveryStats final
        {
            std::size_t Files{};
            std::size_t Assemblies{};
            std::size_t Rejected{};
        };

        [[nodiscard]]
        HostResult<std::optional<ManagedBrain>> InspectCandidate(IMetaDataDispenser& dispenser,
            const std::filesystem::path& path, DiscoveryStats& stats, bool configured)
        {
            ++stats.Files;
            IUnknown* rawScope{};
            auto status = dispenser.OpenScope(path.c_str(), 0, IID_IMetaDataImport, &rawScope);
            if (FAILED(status) || !rawScope)
            {
                if (configured)
                    return std::unexpected(std::format(L"Cannot open metadata for {} (HRESULT 0x{:08X}).",
                        path.filename().wstring(), static_cast<std::uint32_t>(status)));
                return std::nullopt;
            }
            ComOwner<IUnknown> scope(rawScope);

            void* rawImport = nullptr;
            status = scope->QueryInterface(IID_IMetaDataImport, &rawImport);
            if (FAILED(status) || rawImport == nullptr)
            {
                return std::nullopt;
            }
            ComOwner<IMetaDataImport> metadata(static_cast<IMetaDataImport*>(rawImport));

            void* rawAssemblyImport = nullptr;
            status = scope->QueryInterface(
                IID_IMetaDataAssemblyImport,
                &rawAssemblyImport);
            if (FAILED(status) || rawAssemblyImport == nullptr)
            {
                return std::nullopt;
            }
            ComOwner<IMetaDataAssemblyImport> assemblyMetadata(
                static_cast<IMetaDataAssemblyImport*>(rawAssemblyImport));

            mdAssembly assemblyToken = mdAssemblyNil;
            status = assemblyMetadata->GetAssemblyFromScope(&assemblyToken);
            if (FAILED(status) || assemblyToken == mdAssemblyNil)
            {
                return std::nullopt;
            }

            ++stats.Assemblies;
            auto values = ReadAssemblyMetadata(
                metadata.get(),
                assemblyToken,
                path);
            if (!values)
            {
                return std::unexpected(values.error());
            }

            const std::wstring* role = FindValue(*values, RoleKey);
            if (role == nullptr || *role != L"ManagedBrain")
            {
                return std::nullopt;
            }

            const std::wstring* contractId =
                FindValue(*values, ContractIdKey);
            const std::wstring* entryType =
                FindValue(*values, EntryTypeKey);
            const std::wstring* entryMethod =
                FindValue(*values, EntryMethodKey);

            if (contractId == nullptr ||
                entryType == nullptr ||
                entryMethod == nullptr ||
                *contractId != ManagedBrainContractId)
            {
                return std::unexpected(
                    L"The managed-brain contract is missing or incompatible in " +
                    path.filename().wstring() + L".");
            }

            if (!IsSupportedText(*entryType) ||
                !IsSupportedText(*entryMethod))
            {
                return std::unexpected(
                    L"The managed-brain entry-point metadata is invalid in " +
                    path.filename().wstring() + L".");
            }

            ManagedBrain brain{};
            brain.Assembly = path;
            brain.RuntimeConfiguration =
                path.parent_path() /
                (path.stem().wstring() + L".runtimeconfig.json");
            brain.AssemblyName = path.stem().wstring();
            brain.EntryType = *entryType;
            brain.EntryMethod = *entryMethod;
            return brain;
        }

        [[nodiscard]]
        std::wstring JoinCandidateNames(
            std::span<const ManagedBrain> candidates)
        {
            std::wstring result;
            for (std::size_t index = 0; index < candidates.size(); ++index)
            {
                if (index != 0)
                {
                    result += L", ";
                }
                result += candidates[index].Assembly.filename().wstring();
            }
            return result;
        }
    }

    HostResult<ManagedBrain> DiscoverManagedBrain(const HostState& state) noexcept
    {
        try
        {
            if (!HostAcceptingWork()) return std::unexpected(L"Host authority was revoked.");
            void* rawDispenser{};
            const auto status = MetaDataGetDispenser(
                CLSID_CorMetaDataDispenser, IID_IMetaDataDispenser, &rawDispenser);
            if (FAILED(status) || !rawDispenser)
                return std::unexpected(std::format(L"Windows metadata services unavailable (HRESULT 0x{:08X}).",
                    static_cast<std::uint32_t>(status)));
            ComOwner<IMetaDataDispenser> dispenser(static_cast<IMetaDataDispenser*>(rawDispenser));
            const auto& directory = state.Paths.Directory;
            DiscoveryStats stats{};
            std::wstring inspectedName;
            if (!state.Configuration.BrainAssembly.empty())
            {
                const auto name = state.Configuration.BrainAssembly + L".dll";
                const auto path = directory / name;
                std::error_code error;
                if (std::filesystem::is_regular_file(path, error))
                {
                    inspectedName = name;
                    auto result = InspectCandidate(*dispenser, path, stats, true);
                    if (!result)
                    {
                        ++stats.Rejected;
                        CCHL_LOG(LogLevel::Warning, result.error());
                    }
                    else if (*result) return std::move(**result);
                    else CCHL_LOG(LogLevel::Warning, L"No managed brain declaration in " + name + L".");
                }
                else CCHL_LOG(LogLevel::Warning, L"Configured brain DLL missing or inaccessible: " + path.wstring());
            }

            std::vector<ManagedBrain> candidates;
            std::error_code error;
            std::filesystem::directory_iterator current(directory, error);
            const std::filesystem::directory_iterator end;
            for (; !error && current != end; current.increment(error))
            {
                if (!HostAcceptingWork()) return std::unexpected(L"Host authority was revoked.");
                const auto& path = current->path();
                if (!IsDllPath(path)) continue;
                if (!inspectedName.empty() && CompareStringOrdinal(path.filename().c_str(), -1,
                    inspectedName.c_str(), -1, TRUE) == CSTR_EQUAL) continue;
                std::error_code fileError;
                if (!current->is_regular_file(fileError))
                {
                    if (fileError) CCHL_LOG(LogLevel::Warning, L"Cannot inspect DLL: " + path.filename().wstring());
                    continue;
                }
                auto result = InspectCandidate(*dispenser, path, stats, false);
                if (!result)
                {
                    ++stats.Rejected;
                    CCHL_LOG(LogLevel::Warning, result.error());
                }
                else if (*result) candidates.push_back(std::move(**result));
            }
            if (error)
                return std::unexpected(std::format(L"Cannot scan {} for a managed brain (error {}).",
                    directory.wstring(), error.value()));
            if (candidates.empty())
                return std::unexpected(std::format(
                    L"No compatible managed brain was found. Directory: {}. DLLs checked: {}. "
                    L"Managed assemblies: {}. Inspection errors: {}. "
                    L"Place the managed brain DLL and its matching .runtimeconfig.json beside the host ASI.",
                    directory.wstring(), stats.Files, stats.Assemblies, stats.Rejected));
            if (candidates.size() > 1)
                return std::unexpected(std::format(
                    L"More than one compatible managed brain was found: {}. "
                    L"Select one with [Brain] Assembly in CoreCLRHostLoader.ini.",
                    JoinCandidateNames(candidates)));
            return std::move(candidates.front());
        }
        catch (const std::exception& exception)
        {
            return std::unexpected(L"Managed-brain discovery failed: " +
                DecodeUtf8(exception.what()).value_or(L"Invalid diagnostic text."));
        }
        catch (...)
        {
            return std::unexpected(
                L"Managed-brain discovery failed with an unknown exception.");
        }
    }
}