output "alb_dns_name" { value = aws_lb.this.dns_name }
output "alb_zone_id" { value = aws_lb.this.zone_id }
output "private_subnet_ids" { value = aws_subnet.private[*].id }
output "app_security_group_id" { value = aws_security_group.app.id }
output "msk_bootstrap_brokers" { value = aws_msk_cluster.this.bootstrap_brokers_sasl_scram }
output "msk_scram_secret_arn" { value = aws_secretsmanager_secret.msk_scram.arn }
output "redis_endpoint" { value = aws_elasticache_replication_group.this.configuration_endpoint_address }
output "aurora_endpoint" { value = aws_rds_cluster.this.endpoint }
