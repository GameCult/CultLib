//! `contracts/cultnet/interop/schema-catalog-members.cs-written.msgpack` is written only by the C# reference: the answer of
//! the subscription server to a `schema_catalog_request` that set `includeMembers`, every descriptor key present (nil where
//! unset) and `members` on each. This decodes it into the typed response, and checks that a request keeps its older bytes
//! unless it asks for members.

use cultnet_rs::*;

fn vector() -> Vec<u8> {
    std::fs::read(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../../contracts/cultnet/interop/schema-catalog-members.cs-written.msgpack"
    ))
    .expect("the vector is committed")
}

#[test]
fn schema_catalog_response_written_by_csharp_decodes_with_typed_members() {
    let message = decode_cultnet_message_from_slice(&vector(), CultNetWireContract::CultNetSchemaV0).unwrap();
    let CultNetMessage::SchemaCatalogResponse { message_id, schemas } = message else {
        panic!("expected a schema catalog response");
    };
    assert_eq!(message_id, "catalog-members-vector");
    assert_eq!(schemas.len(), 2);
    assert_eq!(schemas[0].kind, CultNetSchemaKind::DocumentPayload);
    assert_eq!(schemas[0].schema_json, None);
    assert_eq!(
        schemas[0].members.as_deref().unwrap(),
        [
            CultNetSchemaMember {
                slot: 0,
                name: "Id".into(),
                type_name: "string".into(),
                is_reference: false,
                is_many: false,
                target_schema_name: None,
                is_name: true,
                index_alias: Some("id".into()),
            },
            CultNetSchemaMember {
                slot: 1,
                name: "Targets".into(),
                type_name: "ref[]".into(),
                is_reference: true,
                is_many: true,
                target_schema_name: Some("tests.leaf".into()),
                is_name: false,
                index_alias: None,
            },
            CultNetSchemaMember {
                slot: 7,
                name: "Mass".into(),
                type_name: "double".into(),
                is_reference: false,
                is_many: false,
                target_schema_name: None,
                is_name: false,
                index_alias: None,
            },
        ]
    );
    assert_eq!(schemas[1].members.as_deref(), Some(&[][..]));
}

#[test]
fn schema_catalog_request_writes_include_members_only_when_asked() {
    let request = |include_members| CultNetMessage::SchemaCatalogRequest {
        message_id: "m".into(),
        include_schema_json: None,
        include_members,
        schema_ids: None,
        kinds: None,
    };
    let encode = |message: &CultNetMessage| {
        let bytes = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0).unwrap();
        rmpv::decode::read_value(&mut &bytes[..]).unwrap()
    };
    let has = |value: &rmpv::Value, key: &str| value.as_map().unwrap().iter().any(|(k, _)| k.as_str() == Some(key));

    let older = encode(&request(None));
    let asked = encode(&request(Some(true)));
    assert!(!has(&older, "includeMembers"));
    assert!(has(&asked, "includeMembers"));

    let decoded = decode_cultnet_message_from_slice(
        &encode_cultnet_message_to_vec(&request(Some(true)), CultNetWireContract::CultNetSchemaV0).unwrap(),
        CultNetWireContract::CultNetSchemaV0,
    )
    .unwrap();
    assert_eq!(decoded, request(Some(true)));
}

#[test]
fn schema_catalog_request_for_members_is_refused_by_the_legacy_contract_not_sent_without_the_ask() {
    let request = |include_members| CultNetMessage::SchemaCatalogRequest {
        message_id: "m".into(),
        include_schema_json: None,
        include_members,
        schema_ids: None,
        kinds: None,
    };
    let error = encode_cultnet_message_to_vec(&request(Some(true)), CultNetWireContract::GameCultNetworkingV0).unwrap_err();
    assert!(error.to_string().contains("includeMembers"), "{error}");
    assert!(encode_cultnet_message_to_vec(&request(None), CultNetWireContract::GameCultNetworkingV0).is_ok());
}
