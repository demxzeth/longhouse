#pragma once

#include <cstdint>
#include <string>
#include <string_view>

namespace longhouse {

struct FName {
    uint32_t ComparisonIndex = 0;
    uint32_t Number = 0;

    uint64_t to_raw() const {
        return static_cast<uint64_t>(ComparisonIndex) | (static_cast<uint64_t>(Number) << 32);
    }

    static FName from_raw(uint64_t raw) {
        return FName{
            static_cast<uint32_t>(raw & 0xFFFFFFFFu),
            static_cast<uint32_t>(raw >> 32)
        };
    }
};
static_assert(sizeof(FName) == 8, "FName must be 8 bytes");

struct FNameEntryHeader {
    uint16_t bIsWide : 1;
    uint16_t LowercaseProbeHash : 5;
    uint16_t Len : 10;
};
static_assert(sizeof(FNameEntryHeader) == 2, "FNameEntryHeader must be 2 bytes");

struct FNameEntry {
    FNameEntryHeader Header;
    union {
        char AnsiName[1024];
        wchar_t WideName[1024];
    };

    std::string to_string() const;
};

struct FNamePool {
    uint8_t Lock[8];
    uint32_t CurrentBlock;
    uint32_t CurrentByteCursor;
    uint8_t* Blocks[8192];

    const FNameEntry* get_entry(uint32_t index) const;
    std::string to_string(FName name) const;
};

struct UObject;
struct UClass;
struct UFunction;

struct FUObjectItem {
    UObject* Object;
    int32_t Flags;
    int32_t ClusterRootIndex;
    int32_t SerialNumber;
};
static_assert(sizeof(FUObjectItem) == 24, "FUObjectItem must be 24 bytes on Win64");

struct FUObjectArray {
    static constexpr int32_t kNumElementsPerChunk = 65536;

    int32_t ObjFirstGCIndex;
    int32_t ObjLastNonGCIndex;
    int32_t MaxObjectsNotConsideredByGC;
    bool OpenForDisambiguation;
    uint8_t Pad0[3];

    struct FChunkedFixedUObjectArray {
        FUObjectItem** Objects;
        FUObjectItem* PreAllocatedObjects;
        int32_t MaxElements;
        int32_t NumElements;
        int32_t MaxChunks;
        int32_t NumChunks;

        UObject* get_by_index(int32_t index) const;
    } ObjObjects;
};
static_assert(offsetof(FUObjectArray, ObjObjects) == 0x10, "UE 4.27 FUObjectArray::ObjObjects offset must be 0x10");

struct UObject {
    void** VTable;
    int32_t ObjectFlags;
    int32_t InternalIndex;
    UClass* ClassPrivate;
    FName NamePrivate;
    UObject* OuterPrivate;
};
static_assert(sizeof(UObject) == 0x28, "UE 4.27 UObject size must be 0x28");

struct UField : public UObject {
    UField* Next;
};
static_assert(sizeof(UField) == 0x30, "UE 4.27 UField size must be 0x30");

struct FFieldClass {
    FName Name;
    uint64_t Id;
    uint64_t CastFlags;
    uint32_t ClassFlags;
    uint32_t Pad0;
    FFieldClass* SuperClass;
    struct FField* DefaultObject;
};

struct FField {
    void** VTable;
    void* ClassPrivate;
    void* OwnerContainer;
    bool bOwnerIsUObject;
    uint8_t OwnerPad[7];
    FField* Next;
    FName NamePrivate;
    int32_t FlagsPrivate;
};
static_assert(offsetof(FField, Next) == 0x20, "UE 4.27 FField::Next offset must be 0x20");
static_assert(offsetof(FField, NamePrivate) == 0x28, "UE 4.27 FField::NamePrivate offset must be 0x28");

struct FProperty : public FField {
    int32_t ArrayDim;
    int32_t ElementSize;
    uint64_t PropertyFlags;
    uint16_t RepIndex;
    uint8_t BlueprintReplicationCondition;
    int32_t Offset_Internal;
    FName RepNotifyFunc;
    FProperty* PropertyLinkNext;
    FProperty* NextRef;
    FProperty* DestructorLinkNext;
    FProperty* PostConstructLinkNext;
};
static_assert(offsetof(FProperty, Offset_Internal) == 0x4C, "UE 4.27 FProperty::Offset_Internal offset must be 0x4C");
static_assert(sizeof(FProperty) == 0x78, "UE 4.27 FProperty size must be 0x78");

struct FBoolProperty : public FProperty {
    uint8_t FieldSize;
    uint8_t ByteOffset;
    uint8_t ByteMask;
    uint8_t FieldMask;
};
static_assert(offsetof(FBoolProperty, FieldSize) == 0x78, "UE 4.27 FBoolProperty::FieldSize offset must be 0x78");

struct FArrayProperty : public FProperty {
    FProperty* Inner;
};
static_assert(offsetof(FArrayProperty, Inner) == 0x78, "UE 4.27 FArrayProperty::Inner offset must be 0x78");

struct FStructProperty : public FProperty {
    struct UStruct* Struct;
};
static_assert(offsetof(FStructProperty, Struct) == 0x78, "UE 4.27 FStructProperty::Struct offset must be 0x78");

struct UStruct : public UField {
    uint8_t StructBaseChain[0x10];
    UStruct* SuperStruct;
    UField* Children;
    FField* ChildProperties;
    int32_t PropertiesSize;
    int32_t MinAlignment;
    uint8_t ScriptAndPropertyLinks[0x50];
};
static_assert(sizeof(UStruct) == 0xB0, "UE 4.27 UStruct size must be 0xB0");

struct UClass : public UStruct {
};

struct UFunction : public UStruct {
    uint32_t FunctionFlags;
    uint8_t NumParms;
    uint16_t ParmsSize;
    uint16_t ReturnValueOffset;
    uint16_t RPCId;
    uint16_t RPCResponseId;
    FProperty* FirstPropertyToInit;
    UFunction* EventGraphFunction;
    int32_t EventGraphCallOffset;
    void* Func;
};
static_assert(offsetof(UFunction, FunctionFlags) == 0xB0, "UE 4.27 UFunction::FunctionFlags offset must be 0xB0");
static_assert(offsetof(UFunction, Func) == 0xD8, "UE 4.27 UFunction::Func offset must be 0xD8");

class UE5Context {
public:
    static UE5Context& instance();

    bool initialize_from_process();

    void set_gobjects(FUObjectArray* gobjects) { gobjects_ = gobjects; }
    void set_gnames(FNamePool* gnames) { gnames_ = gnames; }
    void set_process_event_address(uintptr_t addr) { process_event_addr_ = addr; }

    FUObjectArray* gobjects() const { return gobjects_; }
    FNamePool* gnames() const { return gnames_; }
    uintptr_t process_event_address() const { return process_event_addr_; }

    int32_t get_object_count() const;
    UObject* get_object_by_index(int32_t index) const;
    std::string get_object_name(const UObject* obj) const;
    std::string get_object_full_name(const UObject* obj) const;

    UObject* find_object(std::string_view full_name) const;
    UClass* find_class(std::string_view class_name) const;
    UFunction* find_function(UClass* uclass, std::string_view func_name) const;
    FProperty* find_property(UStruct* ustruct, std::string_view prop_name) const;

    std::string fname_to_string(uint64_t fname_raw) const;
    uint64_t string_to_fname(std::string_view name) const;

    void invoke_process_event(UObject* obj, UFunction* func, void* params) const;

private:
    UE5Context() = default;

    FUObjectArray* gobjects_ = nullptr;
    FNamePool* gnames_ = nullptr;
    uintptr_t process_event_addr_ = 0;
};

} // namespace longhouse
