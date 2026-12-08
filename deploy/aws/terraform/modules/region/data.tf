# ---------------------------------------------------------------- ElastiCache (Valkey, Redis OSS compatible)
# Cluster mode: 3 shards × (1 primary + 2 replicas) across 3 AZs. Losing a node fails over in seconds; losing the
# whole cluster degrades to DynamoDB reads behind the per-instance bulkhead (docs/failure-modes.md).
resource "aws_elasticache_subnet_group" "this" {
  name       = "${var.name}-cache"
  subnet_ids = aws_subnet.private[*].id
}

resource "aws_elasticache_parameter_group" "this" {
  name   = "${var.name}-valkey8"
  family = "valkey8"
  parameter {
    name  = "maxmemory-policy"
    value = "volatile-ttl" # every key has a TTL; evict short-lived negative entries before long-lived tombstones
  }
  parameter {
    name  = "cluster-enabled"
    value = "yes"
  }
}

resource "aws_elasticache_replication_group" "this" {
  replication_group_id       = "${var.name}-cache"
  description                = "Regional link cache, rate limiter, invalidation pub/sub"
  engine                     = "valkey"
  engine_version             = "8.0"
  node_type                  = var.datastore_sizing.cache_node_type
  num_node_groups            = var.datastore_sizing.cache_shards
  replicas_per_node_group    = var.datastore_sizing.cache_replicas
  automatic_failover_enabled = true
  multi_az_enabled           = true
  parameter_group_name       = aws_elasticache_parameter_group.this.name
  subnet_group_name          = aws_elasticache_subnet_group.this.name
  security_group_ids         = [aws_security_group.data.id]
  transit_encryption_enabled = true
  at_rest_encryption_enabled = true
  snapshot_retention_limit   = 1
}

# ---------------------------------------------------------------- Aurora PostgreSQL (member of the global cluster)
resource "aws_db_subnet_group" "this" {
  name       = "${var.name}-db"
  subnet_ids = aws_subnet.private[*].id
}

resource "aws_rds_cluster" "this" {
  cluster_identifier          = "${var.name}-control-${var.region}"
  engine                      = "aurora-postgresql"
  engine_version              = "17.4"
  global_cluster_identifier   = var.aurora_global_id
  database_name               = var.is_primary ? "urlshortener" : null
  master_username             = var.is_primary ? "app_admin" : null
  manage_master_user_password = var.is_primary ? true : null
  db_subnet_group_name        = aws_db_subnet_group.this.name
  vpc_security_group_ids      = [aws_security_group.data.id]
  storage_encrypted           = true
  backup_retention_period     = 14
  deletion_protection         = true
  skip_final_snapshot         = false
  final_snapshot_identifier   = "${var.name}-control-${var.region}-final"
  lifecycle { ignore_changes = [replication_source_identifier, global_cluster_identifier] }
}

resource "aws_rds_cluster_instance" "this" {
  count               = 2 # writer + reader in different AZs (secondary region: 2 readers, one promoted on failover)
  identifier          = "${var.name}-control-${var.region}-${count.index}"
  cluster_identifier  = aws_rds_cluster.this.id
  engine              = aws_rds_cluster.this.engine
  engine_version      = aws_rds_cluster.this.engine_version
  instance_class      = var.datastore_sizing.aurora_instance_class
  monitoring_interval = 15
}

# ---------------------------------------------------------------- MSK (click stream)
resource "aws_kms_key" "msk" {
  description         = "${var.name} MSK SCRAM secret"
  enable_key_rotation = true
}

resource "aws_secretsmanager_secret" "msk_scram" {
  name       = "AmazonMSK_${var.name}-${var.region}-app" # MSK requires the AmazonMSK_ prefix
  kms_key_id = aws_kms_key.msk.arn
}

resource "aws_msk_configuration" "this" {
  name           = "${var.name}-${var.region}"
  kafka_versions = ["3.8.x"]
  server_properties = <<-PROPS
    auto.create.topics.enable=false
    default.replication.factor=3
    min.insync.replicas=2
    num.partitions=48
    log.retention.hours=168
  PROPS
}

resource "aws_msk_cluster" "this" {
  cluster_name           = "${var.name}-${var.region}"
  kafka_version          = "3.8.x"
  number_of_broker_nodes = 3
  broker_node_group_info {
    instance_type   = var.datastore_sizing.msk_instance_type
    client_subnets  = aws_subnet.private[*].id
    security_groups = [aws_security_group.data.id]
    storage_info {
      ebs_storage_info { volume_size = var.datastore_sizing.msk_volume_gb }
    }
  }
  configuration_info {
    arn      = aws_msk_configuration.this.arn
    revision = aws_msk_configuration.this.latest_revision
  }
  client_authentication {
    sasl { scram = true }
  }
  encryption_info {
    encryption_in_transit {
      client_broker = "TLS"
      in_cluster    = true
    }
  }
  open_monitoring {
    prometheus {
      jmx_exporter { enabled_in_broker = true }
      node_exporter { enabled_in_broker = true }
    }
  }
}

resource "aws_msk_scram_secret_association" "this" {
  cluster_arn     = aws_msk_cluster.this.arn
  secret_arn_list = [aws_secretsmanager_secret.msk_scram.arn]
}
