# ---------------------------------------------------------------- DynamoDB: URL mappings (NoSQL, PK short_code)
# Global table (version 2019.11.21) replicated to the secondary region. On-demand capacity absorbs creation spikes;
# redirect reads mostly never reach it (edge + Redis + L1). Streams are required for global tables and also feed
# the alias-conflict reconciliation job described in docs/failover-runbook.md.
resource "aws_dynamodb_table" "mappings" {
  provider                    = aws.primary
  name                        = "${local.prefix}-url-mappings"
  billing_mode                = "PAY_PER_REQUEST"
  hash_key                    = "short_code"
  deletion_protection_enabled = true
  stream_enabled              = true
  stream_view_type            = "NEW_AND_OLD_IMAGES"

  attribute {
    name = "short_code"
    type = "S"
  }

  point_in_time_recovery { enabled = true } # RPO for operator error / corruption: restore to any second in 35 days

  server_side_encryption { enabled = true }

  dynamic "replica" {
    for_each = var.enable_secondary_region ? [var.secondary_region] : []
    content {
      region_name            = replica.value
      point_in_time_recovery = true
    }
  }
}

# Contributor Insights surfaces hot partitions / hot keys (viral links reaching the table).
resource "aws_dynamodb_contributor_insights" "mappings" {
  provider   = aws.primary
  table_name = aws_dynamodb_table.mappings.name
}

# ---------------------------------------------------------------- Aurora PostgreSQL Global Database
# SQL control plane (users, ownership index, plans/quotas, abuse reports, ID allocator) and the click reporting store.
# Writer in the primary region; the secondary region holds a read-only replica promoted during failover (RPO ~1 s typical).
resource "aws_rds_global_cluster" "control" {
  provider                  = aws.primary
  global_cluster_identifier = "${local.prefix}-control"
  engine                    = "aurora-postgresql"
  engine_version            = "17.4"
  database_name             = "urlshortener"
  storage_encrypted         = true
  deletion_protection       = true
}
