#ifndef METADATA_QUERY_H
#define METADATA_QUERY_H
#include <stdbool.h>
#include <stdint.h>

// Each explicit query always validates the main module; no unrelated
// identity data is fetched. Full metadata callers retain their old path.
typedef enum {
    META_QUERY_MAIN=0, META_QUERY_HEAP, META_QUERY_TITLE,
    META_QUERY_VERSION, META_QUERY_BUILD, META_QUERY_COUNT
} MetadataQuery;
typedef struct {
    bool heap, title, version, build;
} MetadataPlan;

static inline bool metadata_query_plan(MetadataQuery query,MetadataPlan* plan)
{
    if(!plan || (unsigned)query>=META_QUERY_COUNT) return false;
    *plan=(MetadataPlan){
        .heap=query==META_QUERY_HEAP,
        .title=query==META_QUERY_TITLE,
        .version=query==META_QUERY_VERSION,
        .build=query==META_QUERY_BUILD
    };
    return true;
}
// Preserve the legacy main module selection for all positive module counts.
static inline int metadata_main_module_index(int32_t count)
{
    return count<=0?-1:count==2?1:0;
}
#endif
